using System.Data;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using SmartPRReview.Application.Reviews;

namespace SmartPRReview.Infrastructure.GitHub;

// Only content addressed by a full commit SHA is reusable without revalidating the PR.
public sealed class GitHubPersistenceHandler(string? connectionString, GitHubRateLimitGate? rateLimits = null) : DelegatingHandler
{
    public static bool IsImmutable(Uri uri) =>
        uri.AbsolutePath.Contains("/contents/", StringComparison.Ordinal) &&
        System.Text.RegularExpressions.Regex.IsMatch(uri.Query, @"(?:^\?|&)ref=[0-9a-fA-F]{40}(?:&|$)");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var cacheable = connectionString is not null && request.Method == HttpMethod.Get && IsImmutable(request.RequestUri!);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            request.RequestUri + "\n" + request.Headers.Authorization + "\n" + string.Join(",", request.Headers.Accept))));
        if (cacheable)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand("SELECT StatusCode, ContentType, Payload FROM dbo.GitHubResponses WHERE CacheKey=@key AND ExpiresAt>SYSDATETIMEOFFSET()", connection);
            command.Parameters.Add("@key", SqlDbType.Char, 64).Value = key;
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var cached = new HttpResponseMessage((HttpStatusCode)reader.GetInt32(0)) { RequestMessage = request, Content = new ByteArrayContent((byte[])reader[2]) };
                if (!reader.IsDBNull(1)) cached.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(reader.GetString(1));
                return cached;
            }
        }
        var response = await (rateLimits ?? GitHubRateLimitGate.Shared).SendAsync(request, () => base.SendAsync(request, ct), ct);
        // Cache absent manifests too: probing each parent directory otherwise consumes many requests.
        if (cacheable && (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound) && response.Content.Headers.ContentLength is null or <= 1048576)
        {
            var original = response.Content;
            var stream = await original.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            while (buffer.Length <= 1048576)
            {
                var read = await stream.ReadAsync(chunk, ct);
                if (read == 0) break;
                buffer.Write(chunk, 0, read);
            }
            var bytes = buffer.ToArray();
            response.Content = buffer.Length > 1048576 ? new PrefixContent(bytes, stream, original) : new ByteArrayContent(bytes);
            foreach (var header in original.Headers) response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (buffer.Length > 1048576) return response;
            original.Dispose();
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand("""
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                UPDATE dbo.GitHubResponses WITH (UPDLOCK, SERIALIZABLE)
                SET StatusCode=@status, ContentType=@type, Payload=@payload, ExpiresAt=DATEADD(day,30,SYSDATETIMEOFFSET()) WHERE CacheKey=@key;
                IF @@ROWCOUNT=0 INSERT dbo.GitHubResponses(CacheKey,StatusCode,ContentType,Payload,ExpiresAt)
                    VALUES(@key,@status,@type,@payload,DATEADD(day,30,SYSDATETIMEOFFSET()));
                COMMIT;
                """, connection);
            command.Parameters.Add("@key", SqlDbType.Char, 64).Value = key;
            command.Parameters.Add("@status", SqlDbType.Int).Value = (int)response.StatusCode;
            command.Parameters.Add("@type", SqlDbType.NVarChar, 256).Value = (object?)response.Content.Headers.ContentType?.ToString() ?? DBNull.Value;
            command.Parameters.Add("@payload", SqlDbType.VarBinary, -1).Value = bytes;
            await command.ExecuteNonQueryAsync(ct);
        }
        return response;
    }

    private sealed class PrefixContent(byte[] prefix, Stream remainder, HttpContent original) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(prefix);
            await remainder.CopyToAsync(stream);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) original.Dispose();
            base.Dispose(disposing);
        }
    }
}
