using System.Net;
using System.Text.Json;

namespace FiveHead.Mcp.Host;

/// <summary>Turns a shared-store error response into a message a person can act on.</summary>
internal static class RemoteStoreErrors
{
    public static string Message(string body, HttpStatusCode status)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                return message.GetString()!;
            }
        }
        catch (JsonException)
        {
            // Not JSON. Fall through to the status code.
        }

        return $"Shared memory store returned {(int)status}.";
    }

    public static void EnsureSuccess(HttpStatusCode status, string body)
    {
        if ((int)status is >= 200 and < 300)
        {
            return;
        }

        throw new InvalidOperationException(Message(body, status));
    }
}
