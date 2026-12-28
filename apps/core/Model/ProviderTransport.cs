using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using YCraSy.Agent.Runtime.Configuration;

namespace YCraSy.Agent.Runtime.Model;

// Only exposed on the account socket. The SSH relay never forwards this route.
internal static class ProviderTransport
{
    public static async Task ForwardAsync(HttpContext context, SecretStore secrets, IHttpClientFactory clients)
    {
        var input = context.Request;
        var output = context.Response;
        output.Headers.CacheControl = "no-store";
        var ct = context.RequestAborted;
        if (input.Headers.ContainsKey("Origin") || input.Headers["X-YcraSy-Client"] != "extension" ||
            !Uri.TryCreate(input.Headers["X-YcraSy-Target"], UriKind.Absolute, out var target) ||
            (target.Scheme != "https" && !(target.Scheme == "http" && target.IsLoopback)) ||
            target.UserInfo.Length > 0 || target.Fragment.Length > 0 || target.Query.Length > 0 ||
            !Allowed(input.Method, target.AbsolutePath))
        {
            output.StatusCode = 403;
            return;
        }

        var key = await secrets.ReadAsync(target.GetLeftPart(UriPartial.Authority), ct);
        if (string.IsNullOrWhiteSpace(key)) { output.StatusCode = 401; return; }
        using var request = new HttpRequestMessage(new HttpMethod(input.Method), target);
        if (HttpMethods.IsPost(input.Method))
        {
            if (!MediaTypeHeaderValue.TryParse(input.ContentType, out var media) ||
                media.MediaType is not ("application/json" or "multipart/form-data"))
            {
                output.StatusCode = 415;
                return;
            }
            request.Content = new StreamContent(input.Body);
            request.Content.Headers.ContentType = media;
            request.Content.Headers.ContentLength = input.ContentLength;
        }
        request.Headers.Authorization = new("Bearer", key.Trim());
        using var http = clients.CreateClient("provider");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            output.StatusCode = (int)response.StatusCode is >= 400 and <= 599 ? (int)response.StatusCode : 502;
            if (response.Headers.RetryAfter is { } delay) output.Headers.RetryAfter = delay.ToString();
            return;
        }
        output.StatusCode = (int)response.StatusCode;
        output.ContentType = response.Content.Headers.ContentType?.ToString();
        await response.Content.CopyToAsync(output.Body, ct);
    }

    private static bool Allowed(string method, string path) => method switch
    {
        "GET" => path.EndsWith("/models", StringComparison.Ordinal),
        "POST" => new[] { "/completions", "/files", "/tools/search" }
            .Any(suffix => path.EndsWith(suffix, StringComparison.Ordinal)),
        "DELETE" => Regex.IsMatch(path, @"/files/[a-zA-Z0-9_-]{1,256}$"),
        _ => false,
    };
}
