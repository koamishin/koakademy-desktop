using System.Net;
using System.Text.Json;

namespace KoAkademyDesktop.Services.Api;

/// <summary>
/// Trimming/AOT-safe Laravel & HTTP error parser that extracts both top-level "message"
/// and nested "errors": { "field": ["reason"] } validation details so users always see
/// the exact reason an action failed instead of generic HTTP status messages.
/// </summary>
public static class ApiErrorParser
{
    public static string ExtractErrorMessage(string? rawBody, HttpStatusCode statusCode, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(rawBody))
        {
            var trimmed = rawBody.Trim();
            if (trimmed.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        var topMessage = TryReadString(root, "message")
                            ?? TryReadString(root, "error")
                            ?? TryReadString(root, "detail");

                        var fieldErrors = ExtractFieldErrors(root);

                        if (fieldErrors.Count > 0)
                        {
                            var joined = string.Join(" · ", fieldErrors.Take(4));
                            if (fieldErrors.Count > 4)
                            {
                                joined += $" (+{fieldErrors.Count - 4} more)";
                            }

                            if (!string.IsNullOrWhiteSpace(topMessage)
                                && !IsGenericValidationMessage(topMessage)
                                && !joined.Contains(topMessage, StringComparison.OrdinalIgnoreCase))
                            {
                                return $"{topMessage.TrimEnd('.')} — {joined}";
                            }

                            return joined;
                        }

                        if (!string.IsNullOrWhiteSpace(topMessage))
                        {
                            return topMessage;
                        }
                    }
                }
                catch
                {
                    // Non-JSON payload (HTML 502/503/proxy page); fall through to status-based message.
                }
            }
        }

        return statusCode switch
        {
            HttpStatusCode.Unauthorized => "Your session expired or was revoked. Please sign in again.",
            HttpStatusCode.Forbidden => "You do not have permission to perform this action.",
            HttpStatusCode.NotFound => "The requested record or endpoint was not found on the server.",
            HttpStatusCode.Conflict => "A conflict occurred because this record was modified elsewhere. Refresh and try again.",
            HttpStatusCode.TooManyRequests => "Too many requests sent in a short time. Please wait a moment and try again.",
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                => "The KoAkademy server is temporarily unavailable. Please try again in a few moments.",
            _ => string.IsNullOrWhiteSpace(fallback) ? $"Request failed (HTTP {(int)statusCode})." : fallback,
        };
    }

    public static string DescribeTransportException(Exception ex, string defaultAction = "complete this action")
    {
        return ex switch
        {
            TaskCanceledException or OperationCanceledException
                => $"The server took too long to respond while trying to {defaultAction}. Check your connection and try again.",
            HttpRequestException
                => $"Unable to reach the KoAkademy server to {defaultAction}. Check your internet or campus network connection.",
            _ => ex.Message,
        };
    }

    private static List<string> ExtractFieldErrors(JsonElement root)
    {
        var results = new List<string>();
        if (!root.TryGetProperty("errors", out var errorsEl))
        {
            return results;
        }

        if (errorsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in errorsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var msg = item.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(msg) && !results.Contains(msg, StringComparer.OrdinalIgnoreCase))
                            {
                                results.Add(msg);
                            }
                        }
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var msg = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(msg) && !results.Contains(msg, StringComparer.OrdinalIgnoreCase))
                    {
                        results.Add(msg);
                    }
                }
            }
        }
        else if (errorsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in errorsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var msg = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(msg) && !results.Contains(msg, StringComparer.OrdinalIgnoreCase))
                    {
                        results.Add(msg);
                    }
                }
            }
        }

        return results;
    }

    private static string? TryReadString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
        {
            var val = el.GetString()?.Trim();
            return string.IsNullOrWhiteSpace(val) ? null : val;
        }

        return null;
    }

    private static bool IsGenericValidationMessage(string msg)
    {
        return msg.Equals("The given data was invalid.", StringComparison.OrdinalIgnoreCase)
            || msg.Equals("Validation failed.", StringComparison.OrdinalIgnoreCase)
            || msg.Equals("Validation error.", StringComparison.OrdinalIgnoreCase);
    }
}
