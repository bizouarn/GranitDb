using System.Text.RegularExpressions;
using GranitDB.API.Models.Descriptions;

namespace GranitDB.API.Services;

/// <summary>Une description écrite par une règle ; <see cref="Uncertain" /> : à relire, jamais acceptée en lot.</summary>
public record RuleDescription(string Text, bool Uncertain);

/// <summary>
///     Descriptions de colonnes déduites du seul catalogue, sans modèle d'IA : clé primaire, reprise d'une colonne de même nom déjà
///     documentée dans la base, clé étrangère, noms conventionnels et, en mode « règles seules », profil. Rien ne sort du serveur : les
///     colonnes sensibles sont donc décrites aussi.
/// </summary>
public class DescriptionRules
{
    /// <summary>Origine écrite dans <c>Model</c>, puis dans l'historique (« proposé par règles »).</summary>
    public const string Source = "règles";

    private const string AlwaysEmpty = "Toujours vide dans les données profilées.";
    private const string Constant = "Valeur identique sur toutes les lignes profilées.";

    /// <summary>Des noms dont le sens change d'une table à l'autre : leur description n'est jamais reprise ailleurs.</summary>
    private static readonly HashSet<string> Generic = new(StringComparer.Ordinal)
    {
        "id", "nom", "name", "code", "libelle", "label", "designation", "description", "titre", "title", "type", "statut", "status", "etat",
        "state", "valeur", "value", "date", "montant", "amount", "quantite", "quantity", "qte", "prix", "price", "total", "numero", "num",
        "no", "ordre", "order", "rang", "position", "actif", "active", "reference", "ref", "key", "cle", "data", "note", "flag"
    };

    /// <summary>Noms conventionnels, comparés en entier (<c>email_verified_at</c> n'est pas une adresse e-mail).</summary>
    private static readonly (string[] Names, string Text)[] Conventions =
    [
        (["created_at", "created_on", "creation_date", "date_creation", "date_created"], "Date de création de l'enregistrement."),
        (["updated_at", "updated_on", "modified_at", "modified_on", "modification_date", "date_modification", "last_modified"],
            "Date de dernière modification de l'enregistrement."),
        (["deleted_at", "deleted_on", "date_suppression"], "Date de suppression logique ; vide tant que l'enregistrement n'est pas supprimé."),
        (["created_by", "cree_par"], "Auteur de la création de l'enregistrement."),
        (["updated_by", "modified_by", "modifie_par"], "Auteur de la dernière modification de l'enregistrement."),
        (["is_deleted", "deleted"], "Indique que l'enregistrement est supprimé (suppression logique)."),
        (["row_version", "rowversion"], "Version de l'enregistrement, pour détecter les modifications concurrentes."),
        (["email", "mail", "e_mail", "courriel"], "Adresse e-mail."),
        (["comment", "comments", "commentaire", "commentaires"], "Commentaire libre.")
    ];

    private readonly Dictionary<string, TableInfo> _tables;
    private readonly Dictionary<string, ColumnInfo> _columns;
    private readonly ILookup<string, ColumnInfo> _byTable;
    private readonly ILookup<string, string> _references; // colonne qui référence -> colonnes référencées
    private readonly ILookup<string, ColumnInfo> _described; // « nom|famille » -> colonnes déjà documentées

    public DescriptionRules(IEnumerable<TableInfo> tables, IReadOnlyCollection<ColumnInfo> columns, IEnumerable<RelationInfo> relations)
    {
        _tables = tables.ToDictionary(t => t.Id);
        _columns = columns.ToDictionary(c => c.Id);
        _byTable = columns.ToLookup(c => c.TableId);
        _references = relations.SelectMany(r => r.Pairs()).ToLookup(p => p.Second, p => p.First);
        // Une clé primaire décrit sa propre table, un constat de profil ses propres données : ni l'une ni l'autre ne se reprend.
        _described = columns.Where(c => !c.IsPrimaryKey && !string.IsNullOrWhiteSpace(c.Description) &&
                                        c.Description != AlwaysEmpty && c.Description != Constant)
            .ToLookup(Key);
    }

    private static string Normalized(string name) => string.Join("_", RelationCandidates.Words(name));

    private static string Key(ColumnInfo column) => $"{Normalized(column.Name)}|{RelationCandidates.TypeFamily(column.DataType)}";

    /// <summary>
    ///     La description que les règles savent écrire pour cette colonne, ou <c>null</c>. <paramref name="profile" /> n'est donné qu'en
    ///     mode « règles seules » : en hybride, un simple constat priverait la colonne d'une vraie description par le modèle.
    /// </summary>
    public RuleDescription? Describe(ColumnInfo column, ColumnProfileInfo? profile = null)
    {
        var table = _tables[column.TableId];
        var target = Target(column);

        if (column.IsPrimaryKey)
        {
            var key = _byTable[table.Id].Count(c => c.IsPrimaryKey) == 1
                ? $"Identifiant unique de la table « {table.Name} »"
                : $"Partie de la clé primaire de la table « {table.Name} »";
            return new RuleDescription(target == null ? key + "." : $"{key} ; référence la table « {target.Value.Table.Name} ».", false);
        }

        var name = Normalized(column.Name);
        if (!Generic.Contains(name))
        {
            var same = _described[Key(column)].Where(c => c.Id != column.Id)
                .GroupBy(c => c.Description!.Trim()).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToList();
            // Des textes qui divergent : le plus fréquent est proposé, mais à relire.
            if (same.Count > 0) return new RuleDescription(same[0].Key, same.Count > 1);
        }

        if (target != null)
        {
            var (parentTable, parent) = target.Value;
            var text = $"Référence vers la table « {parentTable.Name} » (colonne {parent.Name})";
            var about = Regex.Replace(parentTable.Description ?? "", @"\s+", " ").Trim();
            if (about.Length > 120) about = about[..120].TrimEnd() + "…";
            return new RuleDescription(about.Length == 0 ? text + "." : $"{text} : {about}", false);
        }

        foreach (var (names, text) in Conventions)
            if (names.Contains(name))
                return new RuleDescription(text, false);

        if (profile == null) return null;
        return ProfileKind.Of(profile.RowCount, profile.NullCount, profile.DistinctCount) switch
        {
            "empty" when profile.RowCount > 0 => new RuleDescription(AlwaysEmpty, true),
            "constant" => new RuleDescription(Constant, true),
            _ => null
        };
    }

    /// <summary>La table et la colonne référencées, pour une clé étrangère (détectée ou saisie).</summary>
    private (TableInfo Table, ColumnInfo Column)? Target(ColumnInfo column)
    {
        foreach (var id in _references[column.Id])
            if (_columns.TryGetValue(id, out var parent) && parent.Id != column.Id)
                return (_tables[parent.TableId], parent);
        return null;
    }
}
