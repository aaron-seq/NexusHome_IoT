using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NexusHome.Web.Services;

/// <summary>
/// Who is signed in, and the only place that sends requests to the API. The access token stays in
/// this object and never reaches browser storage, so reloading the page signs out until the API
/// offers refresh tokens (#37).
/// </summary>
public sealed class Session(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new UtcDateTimeConverter() } };

    public string? Token { get; private set; }

    public string? UserName { get; private set; }

    /// <summary>Why the sign-in page is shown, if the user did not ask for it.</summary>
    public string? Notice { get; private set; }

    public event Action? Changed;

    public async Task SignInAsync(string userName, string password)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/v1/Auth/login", new { userName, password });
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new ApiException("Wrong user name or password.");
        }

        var login = await ReadAsync<Login>(response);
        Set(login.Token, login.Username, null);
    }

    public void SignOut() => Set(null, null, null);

    /// <summary>Sends a request and reads the answer.</summary>
    /// <exception cref="ApiException">It failed. The message is written for the user.</exception>
    public async Task<T> SendAsync<T>(HttpMethod method, string path, object? body = null)
    {
        using var response = await SendSignedInAsync(method, path, body);
        return await ReadAsync<T>(response);
    }

    /// <inheritdoc cref="SendAsync{T}"/>
    public async Task SendWithoutAnswerAsync(HttpMethod method, string path, object? body = null)
    {
        using var response = await SendSignedInAsync(method, path, body);
        await ThrowIfFailedAsync(response);
    }

    private async Task<HttpResponseMessage> SendSignedInAsync(HttpMethod method, string path, object? body)
    {
        var token = Token;
        var response = await SendAsync(method, path, body);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();

        // A slow answer to an old token must not end a session that started in the meantime.
        if (token == Token)
        {
            Set(null, null, "Your session has ended. Sign in again to continue.");
        }

        throw new ApiException("Your session has ended.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (Token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            return await http.SendAsync(request);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            throw new ApiException("NexusHome cannot be reached. Check that it is running and that you are on the same network.");
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        await ThrowIfFailedAsync(response);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ApiException("The server sent an answer that this page cannot read.");
        }
    }

    private static async Task ThrowIfFailedAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        throw new ApiException(response.StatusCode switch
        {
            HttpStatusCode.Forbidden => "Your account is not allowed to do this.",
            HttpStatusCode.TooManyRequests => "Too many requests. Wait a minute, then try again.",
            _ => ReadProblem(await response.Content.ReadAsStringAsync()) ?? $"The server reported error {(int)response.StatusCode}."
        });
    }

    // The API answers with { error }, { message } or a problem document with { errors } or { detail }.
    private static string? ReadProblem(string body)
    {
        try
        {
            var problem = JsonSerializer.Deserialize<JsonElement>(body);
            if (problem.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (problem.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                return string.Join(" ", errors.EnumerateObject().SelectMany(field => field.Value.EnumerateArray()));
            }

            foreach (var name in new[] { "error", "detail", "message" })
            {
                if (problem.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String)
                {
                    return text.GetString()!.TrimEnd('.') + ".";
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON, for example a proxy's error page.
        }

        return null;
    }

    private void Set(string? token, string? userName, string? notice)
    {
        (Token, UserName, Notice) = (token, userName, notice);
        Changed?.Invoke();
    }

    private sealed record Login(string Token, string Username);

    // SQLite returns times without a zone. The API stores every time in UTC.
    private sealed class UtcDateTimeConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var value = reader.GetDateTime();
            return value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();
        }

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToUniversalTime());
    }
}

/// <summary>A request that failed, with a message written for the user.</summary>
public sealed class ApiException(string message) : Exception(message);
