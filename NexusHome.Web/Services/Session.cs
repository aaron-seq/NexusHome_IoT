using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.JSInterop;

namespace NexusHome.Web.Services;

/// <summary>
/// Who is signed in, and the only place that sends requests to the API. The access token stays in
/// this object. What survives a reload is the API's refresh cookie, which no script can read.
/// </summary>
public sealed class Session(HttpClient http, IJSRuntime js)
{
    private const string Unreachable = "NexusHome cannot be reached. Check that it is running and that you are on the same network.";
    private const string TooManyRequests = "Too many requests. Wait a minute, then try again.";
    private const string Ended = "Your session has ended. Sign in again to continue.";
    private const string SomeoneElse = "Someone else signed in with this browser. Sign in again to continue.";
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new UtcDateTimeConverter() } };
    private DateTime _refreshAt;
    private Task? _refresh;

    // Changes with every sign-in and at the end of every session, so that an answer which was still
    // on its way can be told from one that belongs to the current session.
    private int _session;

    public string? Token { get; private set; }

    public string? UserName { get; private set; }

    /// <summary>Only hides what the API would refuse anyway. It decides for itself with every request.</summary>
    public bool IsAdministrator { get; private set; }

    /// <summary>Someone else knows the password. Until there is a new one, the API refuses everything else.</summary>
    public bool MustChangePassword { get; private set; }

    /// <summary>Why the sign-in page is shown, if the user did not ask for it.</summary>
    public string? Notice { get; private set; }

    public event Action? Changed;

    /// <summary>Signs in with the refresh cookie, if the browser has a valid one.</summary>
    /// <exception cref="ApiException">It is unknown whether the cookie is valid.</exception>
    public async Task RestoreAsync()
    {
        await js.InvokeVoidAsync("nexusHome.listenToTabs", DotNetObjectReference.Create(this));
        await RefreshAsync(noticeWhenEnded: null);
    }

    public async Task SignInAsync(string userName, string password)
    {
        using var response = await SendInTurnAsync("login", new { userName, password });
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new ApiException("Wrong user name or password.");
        }

        var login = await ReadAsync<Login>(response);
        _session++;
        Begin(login);
        await js.InvokeVoidAsync("nexusHome.tellTabs", login.Username);
    }

    /// <summary>Signs out here and in the other tabs.</summary>
    /// <exception cref="ApiException">The cookie still works, so the user is still signed in.</exception>
    public async Task SignOutAsync()
    {
        using (var response = await SendInTurnAsync("logout"))
        {
            await ThrowIfFailedAsync(response);
        }

        End(null);
        await js.InvokeVoidAsync("nexusHome.tellTabs", [null]);
    }

    public async Task ChangePasswordAsync(string currentPassword, string newPassword)
    {
        await SendWithoutAnswerAsync(HttpMethod.Post, "api/v1/Auth/change-password", new { currentPassword, newPassword });
        MustChangePassword = false;
        Changed?.Invoke();
        await js.InvokeVoidAsync("nexusHome.tellTabs", UserName);
    }

    /// <param name="userName">Who signed in or changed their password there, or null after a sign-out.</param>
    [JSInvokable]
    public async Task ChangedInAnotherTab(string? userName)
    {
        if (userName is null || userName != UserName)
        {
            End(Token is null ? Notice : userName is null ? "You signed out in another tab." : SomeoneElse);
        }
        else if (MustChangePassword)
        {
            try
            {
                await RefreshAsync(Ended);
            }
            catch (ApiException)
            {
                // This tab asks for the old password until it is loaded again.
            }
        }
    }

    /// <summary>The access token, renewed if it is about to expire.</summary>
    public async Task<string?> GetTokenAsync()
    {
        if (Token is not null && DateTime.UtcNow >= _refreshAt)
        {
            try
            {
                await RefreshAsync(Ended);
            }
            catch (ApiException)
            {
                // The old token may still work for a moment. If it does not, the 401 leads back to a refresh.
            }
        }

        return Token;
    }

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
        var session = _session;
        var used = await GetTokenAsync();
        ThrowIfChanged();
        var response = await SendAsync(method, path, body);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        // Another request may have renewed the token since this one was sent. Try once more, never in a loop.
        response.Dispose();
        ThrowIfChanged();
        if (used == Token)
        {
            await RefreshAsync(Ended);
            ThrowIfChanged();
        }

        response = await SendAsync(method, path, body);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        ThrowIfChanged();
        End(Ended);
        throw new ApiException(Ended);

        // A request is never sent with the token of a later session, which may be another user's.
        void ThrowIfChanged()
        {
            if (Token is null || session != _session)
            {
                throw new ApiException(Ended);
            }
        }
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
            throw new ApiException(Unreachable);
        }
    }

    private async Task<HttpResponseMessage> SendInTurnAsync(string action, object? body = null)
    {
        var answer = await js.InvokeAsync<Answer>("nexusHome.sendInTurn", new Uri(http.BaseAddress!, $"api/v1/Auth/{action}"), body);
        return answer.Status == 0
            ? throw new ApiException(Unreachable)
            : new HttpResponseMessage((HttpStatusCode)answer.Status) { Content = new StringContent(answer.Body) };
    }

    // Two refreshes at once would end the sign-in, so within this tab everyone awaits the same one.
    private Task RefreshAsync(string? noticeWhenEnded)
    {
        return _refresh is { IsCompleted: false } ? _refresh : _refresh = Refresh();

        async Task Refresh()
        {
            var session = _session;
            using var response = await SendInTurnAsync("refresh");
            var login = response.StatusCode == HttpStatusCode.Unauthorized ? null : await ReadAsync<Login>(response);
            if (session != _session)
            {
                return;
            }

            if (login is null)
            {
                End(noticeWhenEnded);
            }
            else if (UserName is not null && login.Username != UserName)
            {
                End(SomeoneElse);
            }
            else
            {
                Begin(login);
            }
        }
    }

    private void Begin(Login login)
    {
        (Token, UserName, Notice) = (login.Token, login.Username, null);
        (IsAdministrator, MustChangePassword) = (login.Role == "Administrator", login.MustChangePassword);

        // A new token that seems to have expired means a wrong clock here. Then only a 401 says when to renew.
        _refreshAt = login.Expiration - Margin > DateTime.UtcNow ? login.Expiration - Margin : DateTime.MaxValue;
        Changed?.Invoke();
    }

    private void End(string? notice)
    {
        _session++;
        (Token, UserName, Notice) = (null, null, notice);
        Changed?.Invoke();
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
            HttpStatusCode.TooManyRequests => TooManyRequests,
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

    private sealed record Login(string Token, string Username, string Role, bool MustChangePassword, DateTime Expiration);

    private sealed record Answer(int Status, string Body);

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
