using System.Text.Json;
using System.Text.Json.Nodes;

namespace RevitWrite.Protocol;

/// <summary>The methods the add-in answers. Anything else is rejected.</summary>
public static class Methods
{
    public const string Status = "status";
    public const string FindElements = "find_elements";
    public const string GetElement = "get_element";
    public const string PreviewIntents = "preview_intents";
    public const string ApplyIntents = "apply_intents";

    public static readonly IReadOnlySet<string> All =
        new HashSet<string> { Status, FindElements, GetElement, PreviewIntents, ApplyIntents };

    /// <summary>How long the add-in keeps a request waiting for Revit before giving up on it.</summary>
    public static TimeSpan Timeout(string method) => method switch
    {
        // Apply waits for a person to read the approval dialog.
        ApplyIntents => TimeSpan.FromMinutes(30),
        PreviewIntents => TimeSpan.FromMinutes(10),
        _ => TimeSpan.FromMinutes(2),
    };
}

public sealed class Request
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Token { get; set; } = "";
    public string Method { get; set; } = "";
    public JsonObject? Params { get; set; }
}

public sealed class Response
{
    public string Id { get; set; } = "";
    public bool Ok { get; set; }
    public JsonNode? Result { get; set; }
    public ErrorInfo? Error { get; set; }

    public static Response Success(string id, object? result) => new()
    {
        Id = id,
        Ok = true,
        Result = result is null ? null : JsonSerializer.SerializeToNode(result, Json.Options),
    };

    public static Response Failure(string id, string code, string message, object? detail = null) => new()
    {
        Id = id,
        Ok = false,
        Error = new ErrorInfo
        {
            Code = code,
            Message = message,
            Detail = detail is null ? null : JsonSerializer.SerializeToNode(detail, Json.Options),
        },
    };
}

public sealed class ErrorInfo
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
    public JsonNode? Detail { get; set; }
}

public static class ErrorCodes
{
    public const string Unauthorized = "unauthorized";
    public const string UnknownMethod = "unknown_method";
    public const string BadRequest = "bad_request";
    public const string InvalidBatch = "invalid_batch";
    public const string NoDocument = "no_document";
    public const string WrongDocument = "wrong_document";
    public const string NotFound = "not_found";
    public const string StalePreview = "stale_preview";
    public const string Rejected = "rejected_by_user";
    public const string Timeout = "timeout";
    public const string Internal = "internal_error";
}
