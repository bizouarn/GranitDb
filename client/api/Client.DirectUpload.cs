using System.Text.Json;
using GranitDb.Client.Models;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;

namespace GranitDb.Client.api;

/// <summary>
///     Envoi du fichier choisi dans un <see cref="InputFile" />. Au-delà de <see cref="DirectUploadThreshold" />, c'est le
///     navigateur qui l'envoie (<c>granitdb.uploadFile</c>), en le lisant sur le disque : le client .NET en WebAssembly garde
///     toute une requête en mémoire, ce qui fait planter l'onglet pour quelques centaines de Mo.
/// </summary>
public partial class Client
{
    private const long DirectUploadThreshold = 50L * 1024 * 1024;

    private const string FileImport = "api/v1/import/sqlite";

    private record UploadResponse(int Status, string? Body);

    /// <summary>Documente le fichier (SQLite ou H2) ; <paramref name="maxMb" /> est la limite annoncée par l'API.</summary>
    public Task<ImportView> ImportFileAsync(IJSRuntime js, InputFile input, IBrowserFile file, int maxMb) =>
        SendFileAsync(js, input, file, maxMb, HttpMethod.Post, FileImport, content => UploadSqliteAsync(content, file.Name, null, null));

    public Task<SyncPreview> PreviewReplaceFileAsync(string id, IJSRuntime js, InputFile input, IBrowserFile file, int maxMb) =>
        SendFileAsync(js, input, file, maxMb, HttpMethod.Post, $"{FileImport}/{Uri.EscapeDataString(id)}/preview",
            content => PreviewReplaceSqliteAsync(id, content, file.Name));

    public Task<ImportView> ReplaceFileAsync(string id, IJSRuntime js, InputFile input, IBrowserFile file, int maxMb) =>
        SendFileAsync(js, input, file, maxMb, HttpMethod.Put, $"{FileImport}/{Uri.EscapeDataString(id)}",
            content => ReplaceSqliteAsync(id, content, file.Name));

    private async Task<T> SendFileAsync<T>(IJSRuntime js, InputFile input, IBrowserFile file, int maxMb, HttpMethod method,
        string route, Func<Stream, Task<T>> inMemory)
    {
        // Sans limite annoncée (API muette), c'est l'API qui refusera.
        var max = maxMb > 0 ? maxMb * 1024L * 1024L : long.MaxValue;
        if (file.Size > max) throw new ApiException($"Fichier trop volumineux ({maxMb} Mo maximum).");

        if (file.Size <= DirectUploadThreshold)
        {
            await using var content = file.OpenReadStream(DirectUploadThreshold);
            return await inMemory(content);
        }

        // Mêmes en-têtes, session et messages d'erreur que les autres appels.
        var response = await js.InvokeAsync<UploadResponse>("granitdb.uploadFile", input.Element!.Value,
            new Uri(http.BaseAddress!, route).AbsoluteUri, method.Method, sessionHandler?.SendCredentials == true);
        if (response.Status == 0) throw new HttpRequestException(response.Body);
        if (response.Status == 401) Unauthorized?.Invoke();
        if (response.Status is < 200 or >= 300) throw new ApiException(MessageOf(response.Status, response.Body));
        return JsonSerializer.Deserialize<T>(response.Body ?? "", new JsonSerializerOptions(JsonSerializerDefaults.Web))
               ?? throw new ApiException("Réponse vide de l'API.");
    }
}
