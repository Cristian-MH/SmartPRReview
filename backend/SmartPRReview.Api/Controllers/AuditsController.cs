using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using SmartPRReview.Infrastructure.Persistence;

namespace SmartPRReview.Api.Controllers;

public sealed record SaveAuditRequest(Guid RunId, Dictionary<string, JsonElement> Tables);

[ApiController]
[Route("api/audits")]
public sealed class AuditsController(IConfiguration configuration, ILogger<AuditsController> logger) : ControllerBase
{
    [HttpPost]
    [RequestSizeLimit(32 * 1024 * 1024)]
    public async Task<IActionResult> Save(SaveAuditRequest request, CancellationToken ct)
    {
        if (request.RunId == Guid.Empty || request.Tables is null ||
            request.Tables.Count != SqlAuditStore.Columns.Count ||
            SqlAuditStore.Columns.Keys.Any(key => !request.Tables.TryGetValue(key, out var rows) || rows.ValueKind != JsonValueKind.Array))
            return Problem(statusCode: 400, detail: "La auditoría debe incluir las siete tablas y un identificador válido.");
        var runs = request.Tables["runs"];
        if (runs.GetArrayLength() != 1 || runs[0].ValueKind != JsonValueKind.Object || !runs[0].TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String ||
            status.GetString() is not ("running" or "completed" or "cancelled" or "failed"))
            return Problem(statusCode: 400, detail: "El estado de la auditoría no es válido.");
        if (!runs[0].TryGetProperty("repository", out var repository) || repository.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(repository.GetString()))
            return Problem(statusCode: 400, detail: "El repositorio es obligatorio.");
        foreach (var (key, rows) in request.Tables)
        {
            var allowed = SqlAuditStore.Columns[key].Split(';').Select(f => f.Split(':')[0]).Append("run_id").ToHashSet();
            foreach (var row in rows.EnumerateArray())
                if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Any(p => !allowed.Contains(p.Name)) ||
                    !row.TryGetProperty("run_id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !Guid.TryParse(id.GetString(), out var parsed) || parsed != request.RunId)
                    return Problem(statusCode: 400, detail: "Las filas contienen columnas o identificadores inválidos.");
        }
        var connection = configuration.GetConnectionString("SmartPRResult");
        if (string.IsNullOrWhiteSpace(connection))
            return Problem(statusCode: 503, detail: "Configura ConnectionStrings__SmartPRResult en el backend para guardar en SQL Server.");
        try
        {
            await new SqlAuditStore(connection).SaveAsync(request.RunId, request.Tables, ct);
            return Ok(new { runId = request.RunId, saved = true });
        }
        catch (SqlException e)
        {
            logger.LogError(e, "Could not save audit {RunId}", request.RunId);
            return Problem(statusCode: 503, detail: "No se pudo guardar en SQL Server. Verifica la conexión y ejecuta audit-schema.sql y audit-single-state.sql en SmartPRResult.");
        }
    }
}
