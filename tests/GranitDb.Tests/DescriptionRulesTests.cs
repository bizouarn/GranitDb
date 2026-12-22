using GranitDB.API.Exceptions;
using GranitDB.API.Models;
using GranitDB.API.Models.Descriptions;
using GranitDB.API.Options;
using GranitDB.API.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GranitDb.Tests;

/// <summary>Descriptions par règles : sans modèle, puis en mode hybride où le modèle ne traite que le reste.</summary>
public sealed class DescriptionRulesTests : IDisposable
{
    private readonly TestCatalog _env = new();
    private readonly ScriptedAiServer _server = new() { Invent = false };

    public void Dispose() => _env.Dispose();

    private DescriptionAssistant Assistant(bool allowAi)
    {
        _env.Options.AllowAi = allowAi;
        var provider = new OpenAiCompatibleProvider(Microsoft.Extensions.Options.Options.Create(_env.Options),
            Microsoft.Extensions.Options.Options.Create(new AiOptions()), NullLogger<OpenAiCompatibleProvider>.Instance, _server);
        return new DescriptionAssistant(_env.Repository, provider, Microsoft.Extensions.Options.Options.Create(_env.Options),
            Microsoft.Extensions.Options.Options.Create(new AiOptions()), NullLogger<DescriptionAssistant>.Instance);
    }

    private async Task<(string Database, Dictionary<string, ColumnInfo> Columns)> ImportAsync()
    {
        var path = _env.NewFile($"{Guid.NewGuid():N}.db");
        TestCatalog.Execute(path, """
            CREATE TABLE clients (id INTEGER PRIMARY KEY, nom TEXT, email TEXT, code_fab TEXT);
            CREATE TABLE commandes (id INTEGER PRIMARY KEY, client_id INTEGER REFERENCES clients(id), created_at TEXT,
                                    email_verified_at TEXT, code_fab TEXT, nom TEXT, total REAL);
            """);
        await using var stream = File.OpenRead(path);
        var database = (await _env.Importer.ImportSqliteAsync(stream, "boutique.db", "Boutique", null, true)).Database.Id;
        var tables = (await _env.Repository.GetAllAsync<TableInfo>([new CatalogFilter("DatabaseId", database)])).ToDictionary(t => t.Id);
        var columns = (await _env.Repository.GetAllAsync<ColumnInfo>([new CatalogFilter("DatabaseId", database)]))
            .ToDictionary(c => $"{tables[c.TableId].Name}.{c.Name}");
        await _env.Repository.ModifyAsync<ColumnInfo>(columns["clients.code_fab"].Id, c => c.Description = "Code du fabricant.");
        await _env.Repository.ModifyAsync<ColumnInfo>(columns["clients.nom"].Id, c => c.Description = "Raison sociale du client.");
        await _env.Repository.ModifyAsync<ColumnInfo>(columns["clients.email"].Id, c => c.IsSensitive = true);
        return (database, columns);
    }

    private static async Task<SuggestionJobView> WaitAsync(DescriptionAssistant assistant, string database)
    {
        for (var i = 0; i < 200; i++)
        {
            var job = assistant.JobOf(database)!;
            if (job.State != "running") return job;
            await Task.Delay(50);
        }

        throw new TimeoutException("la documentation en lot ne se termine pas");
    }

    [Fact]
    public async Task Without_ai_the_rules_describe_keys_conventions_and_repeated_columns_and_never_call_a_model()
    {
        var (database, _) = await ImportAsync();
        var assistant = Assistant(false);

        var job = (await assistant.StartJobAsync(database))!;
        var list = (await assistant.ListAsync(database, null))!.ToDictionary(s => s.TargetLabel);

        Assert.Equal("done", job.State);
        Assert.Equal((list.Count, list.Count), (job.Suggested, job.FromRules));
        Assert.Empty(_server.Prompts);
        Assert.All(list.Values, s => Assert.Equal(("règles", false), (s.Model, s.Uncertain)));
        Assert.Equal("Identifiant unique de la table « commandes ».", list["commandes.id"].Text);
        Assert.Contains("Référence vers la table « clients »", list["commandes.client_id"].Text);
        Assert.Equal("Date de création de l'enregistrement.", list["commandes.created_at"].Text);
        Assert.Equal("Adresse e-mail.", list["clients.email"].Text); // sensible, mais rien ne sort du serveur
        Assert.Equal("Code du fabricant.", list["commandes.code_fab"].Text);
        Assert.DoesNotContain("commandes.nom", list.Keys); // nom générique : le texte d'une autre table ne se reprend pas
        Assert.DoesNotContain("commandes.total", list.Keys);
        Assert.DoesNotContain("commandes.email_verified_at", list.Keys);
    }

    [Fact]
    public async Task Hybrid_sends_the_model_only_what_the_rules_could_not_write()
    {
        var (database, _) = await ImportAsync();
        var assistant = Assistant(true);

        await assistant.StartJobAsync(database);
        var job = await WaitAsync(assistant, database);
        var list = (await assistant.ListAsync(database, null))!.ToDictionary(s => s.TargetLabel);

        Assert.Equal("done", job.State);
        Assert.Equal(list.Count, job.Suggested);
        Assert.Equal("règles", list["commandes.id"].Model);
        Assert.Equal("qwen3:4b-instruct", list["commandes.total"].Model);
        var asked = string.Join("\n", _server.Prompts);
        Assert.Contains("- total (", asked);
        Assert.DoesNotContain("- created_at (", asked);
        Assert.DoesNotContain("- client_id (", asked);
    }

    [Fact]
    public async Task A_rejected_rule_is_left_to_the_model_and_not_proposed_again_by_the_rules()
    {
        var (database, columns) = await ImportAsync();
        var assistant = Assistant(true);
        await assistant.StartJobAsync(database, "rules");
        var rule = (await assistant.ListAsync(database, null))!.Single(s => s.TargetLabel == "commandes.created_at");
        await assistant.RejectAsync(database, rule.Id);

        await assistant.StartJobAsync(database, "rules");
        Assert.DoesNotContain(await assistant.ListAsync(database, null), s => s.TargetLabel == "commandes.created_at");
        var again = (await assistant.SuggestAsync(database, "column", columns["commandes.created_at"].Id))!;

        Assert.Equal("qwen3:4b-instruct", again.Model);
    }

    [Fact]
    public async Task One_column_is_suggested_by_rules_without_ai_and_the_ai_modes_are_refused()
    {
        var (database, columns) = await ImportAsync();
        var assistant = Assistant(false);

        var one = (await assistant.SuggestAsync(database, "column", columns["commandes.client_id"].Id))!;
        var none = await Assert.ThrowsAsync<GranitExceptions>(() => assistant.SuggestAsync(database, "column", columns["commandes.total"].Id));

        Assert.Equal("règles", one.Model);
        Assert.Contains("Aucune règle", none.Message);
        await Assert.ThrowsAsync<GranitExceptions>(() => assistant.StartJobAsync(database, "hybrid"));
        await Assert.ThrowsAsync<GranitExceptions>(() => assistant.StartJobAsync(database, "ai"));
        await Assert.ThrowsAsync<GranitExceptions>(() => assistant.StartJobAsync(database, "autre"));
        Assert.Empty(_server.Prompts);
    }

    [Fact]
    public void Diverging_texts_are_to_review_and_profiles_only_speak_when_given()
    {
        var tables = new[] { new TableInfo { Id = "t", Name = "a" } };
        ColumnInfo Column(string id, string name, string? description = null) =>
            new() { Id = id, TableId = "t", Name = name, DataType = "TEXT", Description = description };
        ColumnInfo[] columns = [Column("1", "code_fab", "Fabricant."), Column("2", "code_fab", "Code usine."), Column("3", "code_fab"), Column("4", "zzz")];
        var rules = new DescriptionRules(tables, columns, []);
        var empty = new ColumnProfileInfo { RowCount = 10, NullCount = 10 };

        Assert.True(rules.Describe(columns[2])!.Uncertain);
        Assert.Null(rules.Describe(columns[3]));
        Assert.True(rules.Describe(columns[3], empty)!.Uncertain);
    }
}
