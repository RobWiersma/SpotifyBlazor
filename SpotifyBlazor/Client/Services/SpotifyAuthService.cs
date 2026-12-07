using Microsoft.JSInterop;
using SpotifyBlazor.Shared.Models;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace SpotifyBlazor.Client.Services;

public class SpotifyAuthService
{
    private readonly HttpClient _http;
    private readonly IJSRuntime _js;
    private readonly ILogger<SpotifyAuthService> _logger;
    private readonly NotificationService _notifications;
    private readonly DemoLibrary _demo;

    public string? AccessToken { get; private set; }
    public string? RefreshToken { get; private set; }
    public DateTime ExpiresAt { get; private set; }

    public event Func<Task>? OnPlaybackChanged;

    // Raised after something is liked or un-liked anywhere (player bar, album page), so an open
    // Liked page can reload
    public event Func<Task>? LibraryChanged;

    public string ApiJwt { get; private set; }

    private const string StorageKey = "spotify_auth";

    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public LoginState State { get; private set; } = LoginState.NotLoggedIn;
    public event Action<LoginState>? LoginStateChanged;

    private void SetState(LoginState newState)
    {
        State = newState;
        LoginStateChanged?.Invoke(newState);
    }

    public SpotifyAuthService(HttpClient http, IJSRuntime js, ILogger<SpotifyAuthService> logger,
        NotificationService notifications, DemoLibrary demo)
    {
        _http = http;
        _js = js;
        _logger = logger;
        _notifications = notifications;
        _demo = demo;

        // A demo song ending moves playback on by itself; refresh the player like any change
        _demo.Changed += NotifyPlaybackChangedAsync;
    }

    private readonly string[] _apiEndpoints = new[]
    {
        "https://spotifyblazor-ayb0fch4d9ceaha2.westus3-01.azurewebsites.net"
    };

    public async Task InitializeFromStorageAsync()
    {
        _logger.LogInformation("Loading tokens from localStorage");

        AccessToken = await _js.InvokeAsync<string>("localStorage.getItem", "spotify_access_token");
        RefreshToken = await _js.InvokeAsync<string>("localStorage.getItem", "spotify_refresh_token");
        ApiJwt = await _js.InvokeAsync<string>("localStorage.getItem", "api_jwt");

        if (!string.IsNullOrEmpty(ApiJwt))
        {
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiJwt);

            _logger.LogInformation("Restored API JWT into HttpClient");
        }

        if (!string.IsNullOrEmpty(AccessToken) &&
            !string.IsNullOrEmpty(ApiJwt))
        {
            SetState(LoginState.LoggedIn);
            _logger.LogInformation("LoginState set to LoggedIn after restore");
        }
        else
        {
            SetState(LoginState.NotLoggedIn);
            _logger.LogInformation("LoginState set to NotLoggedIn after restore");
        }
    }

    public async Task SeekAsync(int positionMs)
    {
        if (string.IsNullOrEmpty(AccessToken))
            return;

        try
        {
            var request = new HttpRequestMessage(
                HttpMethod.Put,
                $"https://api.spotify.com/v1/me/player/seek?position_ms={positionMs}");

            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);

            var response = await _http.SendAsync(request);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Seek failed: {StatusCode}", response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Seek failed");
        }
    }

    public async Task<T> GetAsync<T>(string path)
    {
        foreach (var api in _apiEndpoints)
        {
            try
            {
                _logger.LogInformation("Calling API {Endpoint}/{Path}", api, path);

                var start = DateTime.UtcNow;
                var result = await _http.GetFromJsonAsync<T>($"{api}/{path}");

                _logger.LogInformation(
                    "API {Endpoint}/{Path} succeeded in {ElapsedMs}ms",
                    api,
                    path,
                    (DateTime.UtcNow - start).TotalMilliseconds
                );

                if (result != null)
                    return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "API {Endpoint}/{Path} failed, trying next endpoint",
                    api,
                    path
                );
            }
        }

        _logger.LogError("All API endpoints failed for path {Path}", path);
        throw new Exception("All API endpoints failed.");
    }

    // ---------------------------------------------------------
    // Demo mode: the app runs on DemoLibrary's built-in songs, no Spotify account needed.
    // Remembered in localStorage so a reload stays in the demo.
    // ---------------------------------------------------------
    private const string DemoStorageKey = "demo_mode";

    public bool IsDemo => _demo.IsOn;

    public async Task StartDemoAsync()
    {
        _logger.LogInformation("Starting demo mode");

        await _js.InvokeVoidAsync("localStorage.setItem", DemoStorageKey, "1");
        EnterDemo();
    }

    private void EnterDemo()
    {
        _demo.IsOn = true;
        AccessToken = "demo";
        RefreshToken = null;
        ExpiresAt = DateTime.MaxValue;
        _likedSongsContextUri = null;
        SetState(LoginState.LoggedIn);
    }

    public async Task InitializeAsync()
    {
        _logger.LogInformation("Loading tokens from localStorage");

        // Load the combined saved auth blob (Spotify tokens)
        var json = await _js.InvokeAsync<string>("localStorage.getItem", StorageKey);

        if (!string.IsNullOrEmpty(json))
        {
            var saved = JsonSerializer.Deserialize<SavedAuthLocal>(json);
            if (saved is not null)
            {
                AccessToken = saved.AccessToken;
                RefreshToken = saved.RefreshToken;
                ExpiresAt = saved.ExpiresAt;

                _logger.LogInformation(
                    "Loaded Spotify tokens. HasAccessToken={HasToken} ExpiresAt={ExpiresAt}",
                    !string.IsNullOrEmpty(AccessToken),
                    ExpiresAt
                );
            }
            else
            {
                _logger.LogWarning("Failed to deserialize saved auth tokens");
            }
        }
        else
        {
            _logger.LogInformation("No saved Spotify tokens found");
        }

        var storedJwt = await _js.InvokeAsync<string>("localStorage.getItem", "api_jwt");

        if (!string.IsNullOrWhiteSpace(storedJwt))
        {
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", storedJwt);

            ApiJwt = storedJwt;

            _logger.LogInformation("Restored API JWT into HttpClient");
        }
        else
        {
            _logger.LogInformation("No API JWT found to restore");
        }

        // ---------------------------------------------------------
        // Set login state after restore
        // ---------------------------------------------------------
        if (await _js.InvokeAsync<string?>("localStorage.getItem", DemoStorageKey) == "1")
        {
            EnterDemo();
            _logger.LogInformation("LoginState set to LoggedIn (demo mode) in InitializeAsync");
        }
        else if (!string.IsNullOrEmpty(AccessToken) &&
            !string.IsNullOrEmpty(ApiJwt))
        {
            SetState(LoginState.LoggedIn);
            _logger.LogInformation("LoginState set to LoggedIn in InitializeAsync");
        }
        else
        {
            SetState(LoginState.NotLoggedIn);
            _logger.LogInformation("LoginState set to NotLoggedIn in InitializeAsync");
        }
    }




    private async Task PersistAsync()
    {
        _logger.LogInformation("Persisting tokens to localStorage");

        var saved = new SavedAuth
        {
            AccessToken = AccessToken,
            RefreshToken = RefreshToken,
            ExpiresAt = ExpiresAt
        };

        var json = JsonSerializer.Serialize(saved);
        await _js.InvokeVoidAsync("localStorage.setItem", StorageKey, json);
    }

    public async Task SetInitialTokens(TokenResponseFull token)
    {
        // Begin login flow
        SetState(LoginState.LoggingIn);

        _logger.LogInformation("Setting initial Spotify tokens");

        // Store Spotify tokens
        AccessToken = token.access_token;
        RefreshToken = token.refresh_token;
        ExpiresAt = DateTime.UtcNow.AddSeconds(token.expires_in);

        _logger.LogInformation(
            "Spotify tokens set. HasAccessToken={HasToken} ExpiresAt={ExpiresAt}",
            !string.IsNullOrEmpty(AccessToken),
            ExpiresAt
        );

        // ---------------------------------------------------------
        // Exchange Spotify token for your API JWT
        // ---------------------------------------------------------
        _logger.LogInformation("Exchanging Spotify token for API JWT");

        HttpResponseMessage resp;

        try
        {
            resp = await _http.PostAsJsonAsync("/api/auth/spotify-login",
                new { SpotifyAccessToken = AccessToken });
        }
        catch (Exception ex)
        {
            _logger.LogWarning("API JWT exchange threw exception: {Ex}", ex.Message);
            SetState(LoginState.LoginFailed);
            return;
        }

        if (!resp.IsSuccessStatusCode)
        {
            // The server's problem detail says why (e.g. what Spotify /me returned)
            _logger.LogWarning(
                "API JWT exchange failed StatusCode={StatusCode} Body={Body}",
                resp.StatusCode,
                await resp.Content.ReadAsStringAsync()
            );
            SetState(LoginState.LoginFailed);
            return;
        }

        var jwtResponse = await resp.Content.ReadFromJsonAsync<ApiJwtResponseLocal>();
        ApiJwt = jwtResponse?.jwt;

        if (string.IsNullOrEmpty(ApiJwt))
        {
            _logger.LogWarning("API JWT was null or empty after exchange");
            SetState(LoginState.LoginFailed);
            return;
        }

        _logger.LogInformation("API JWT received and stored");

        // Restore JWT into HttpClient
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiJwt);

        _logger.LogInformation("API JWT applied to HttpClient");

        // ---------------------------------------------------------
        // Persist everything
        // ---------------------------------------------------------
        await PersistAsync();

        _logger.LogInformation("All tokens persisted to localStorage");

        // Login complete
        SetState(LoginState.LoggedIn);
    }



    public async Task<bool> RefreshIfNeededAsync()
    {
        // If no refresh token, cannot refresh
        if (string.IsNullOrWhiteSpace(RefreshToken))
            return false;

        // If not expired, nothing to do
        if (DateTime.UtcNow < ExpiresAt.AddSeconds(-30))
            return true;

        // Only one refresh at a time; concurrent callers wait, then reuse the new token
        await _refreshLock.WaitAsync();

        try
        {
            if (DateTime.UtcNow < ExpiresAt.AddSeconds(-30))
                return true;

            // ---------------------------------------------------------
            // STEP 1: Refresh Spotify access token
            // ---------------------------------------------------------
            var refreshResp = await _http.PostAsJsonAsync("/api/spotify/refresh",
                new RefreshRequest { RefreshToken = RefreshToken });

            if (!refreshResp.IsSuccessStatusCode)
                return false;

            var spotify = await refreshResp.Content.ReadFromJsonAsync<TokenResponseFull>();
            if (spotify is null)
                return false;

            AccessToken = spotify.access_token;
            RefreshToken = spotify.refresh_token ?? RefreshToken;
            ExpiresAt = DateTime.UtcNow.AddSeconds(spotify.expires_in);

            await PersistAsync();

            // ---------------------------------------------------------
            // STEP 2: Exchange Spotify access token for new API JWT
            // ---------------------------------------------------------
            var jwtResp = await _http.PostAsJsonAsync("/api/auth/spotify-login",
                new SpotifyLoginRequest { SpotifyAccessToken = AccessToken });

            if (!jwtResp.IsSuccessStatusCode)
                return false;

            var jwtJson = await jwtResp.Content.ReadFromJsonAsync<JsonElement>();
            var apiJwt = jwtJson.GetProperty("jwt").GetString();

            if (string.IsNullOrWhiteSpace(apiJwt))
                return false;

            // ---------------------------------------------------------
            // STEP 3: Apply JWT to HttpClient
            // ---------------------------------------------------------
            ApplyJwt(apiJwt);

            // ---------------------------------------------------------
            // STEP 4: Persist JWT
            // ---------------------------------------------------------
            await _js.InvokeVoidAsync("localStorage.setItem", "api_jwt", apiJwt);

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task SendClientLogAsync(
        string level,
        string message,
        string? context = null,
        string? page = null,
        string? component = null,
        string? action = null,
        double? durationMs = null)
    {
        _logger.LogInformation(
            "Sending client telemetry Level={Level} Message={Message}",
            level,
            message
        );

        var evt = new TelemetryEvent(
            level,
            message,
            context,
            DateTime.UtcNow.ToString("o"),   // clientTime
            "1.0.0",                         // clientVersion (you can wire this to your build)
            page,
            component,
            action,
            durationMs
        );

        try
        {
            var resp = await _http.PostAsJsonAsync("/api/telemetry", evt);

            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Telemetry send failed StatusCode={StatusCode}",
                    resp.StatusCode
                );
            }
            else
            {
                _logger.LogInformation("Telemetry sent successfully");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending telemetry");
        }
    }



    public async Task<HttpResponseMessage> SendSpotifyAsync(HttpRequestMessage req)
    {
        _logger.LogInformation("SendSpotifyAsync: Preparing request {Method} {Url}",
            req.Method, req.RequestUri);

        await RefreshIfNeededAsync();

        if (!string.IsNullOrEmpty(AccessToken))
        {
            _logger.LogInformation("SendSpotifyAsync: Adding Bearer token");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        var start = DateTime.UtcNow;
        var res = await _http.SendAsync(req);

        _logger.LogInformation("SendSpotifyAsync: Response {StatusCode} in {ElapsedMs}ms",
            res.StatusCode,
            (DateTime.UtcNow - start).TotalMilliseconds);

        return res;
    }
    
    public async Task LogoutAsync()
    {
        _logger.LogInformation("LogoutAsync: Clearing tokens and localStorage");

        AccessToken = null;
        RefreshToken = null;
        ExpiresAt = DateTime.MinValue;

        await _js.InvokeVoidAsync("localStorage.removeItem", StorageKey);

        if (_demo.IsOn)
        {
            await _demo.StopAsync();
            _demo.IsOn = false;
            await _js.InvokeVoidAsync("localStorage.removeItem", DemoStorageKey);
        }

        _likedSongsContextUri = null;   // belongs to the user who just left

        _logger.LogInformation("LogoutAsync: Tokens cleared, notifying state change");
        await NotifyPlaybackChangedAsync();
    }

    public async Task<SpotifyUserProfile?> GetUserProfileAsync()
    {
        _logger.LogInformation("GetUserProfileAsync: Fetching user profile");

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            "https://api.spotify.com/v1/me");

        if (!string.IsNullOrEmpty(AccessToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        _logger.LogInformation("GetUserProfileAsync: Response {StatusCode}", res.StatusCode);

        if (!res.IsSuccessStatusCode)
            return null;

        return await res.Content.ReadFromJsonAsync<SpotifyUserProfile>();
    }

    private string? _likedSongsContextUri;

    // Liked Songs as a playable context. Phones reject the short "spotify:collection:tracks"
    // with 403 "Restriction violated" (the web player accepts it); the user's own collection URI
    // works everywhere.
    public async Task<string> GetLikedSongsContextUriAsync()
    {
        if (_likedSongsContextUri != null)
            return _likedSongsContextUri;

        var profile = await GetUserProfileAsync();
        if (string.IsNullOrEmpty(profile?.Id))
            return "spotify:collection:tracks";

        return _likedSongsContextUri = $"spotify:user:{profile.Id}:collection";
    }

    public async Task<SpotifyPlayerState?> GetNowPlayingAsync()
    {
        _logger.LogInformation("GetNowPlayingAsync: Fetching now playing");

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            "https://api.spotify.com/v1/me/player?additional_types=episode");

        if (!string.IsNullOrEmpty(AccessToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        _logger.LogInformation("GetNowPlayingAsync: Response {StatusCode}", res.StatusCode);

        if (!res.IsSuccessStatusCode || res.StatusCode == System.Net.HttpStatusCode.NoContent)
            return null;

        var json = await res.Content.ReadAsStringAsync();

        _logger.LogInformation(json);

        var returnObj = await res.Content.ReadFromJsonAsync<SpotifyPlayerState>();

        return returnObj;
    }

    public async Task SkipToNextAsync()
    {
        _logger.LogInformation("SkipToNextAsync: Skipping to next track");

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(
            HttpMethod.Post,
            "https://api.spotify.com/v1/me/player/next");

        if (!string.IsNullOrEmpty(AccessToken))
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        _logger.LogInformation(
            "SkipToNextAsync: Response {StatusCode}",
            res.StatusCode);

        if (res.IsSuccessStatusCode)
        {
            await Task.Delay(250);
            await NotifyPlaybackChangedAsync();
        }
    }

    public async Task SkipToPreviousAsync()
    {
        _logger.LogInformation("SkipToPreviousAsync: Skipping to previous track");

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(
            HttpMethod.Post,
            "https://api.spotify.com/v1/me/player/previous");

        if (!string.IsNullOrEmpty(AccessToken))
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        _logger.LogInformation(
            "SkipToPreviousAsync: Response {StatusCode}",
            res.StatusCode);

        if (res.IsSuccessStatusCode)
        {
            await Task.Delay(250);
            await NotifyPlaybackChangedAsync();
        }
    }

    public async Task PauseAsync()
    {
        _logger.LogInformation("PauseAsync: Pausing playback");

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(
            HttpMethod.Put,
            "https://api.spotify.com/v1/me/player/pause");

        if (!string.IsNullOrEmpty(AccessToken))
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        _logger.LogInformation(
            "PauseAsync: Response {StatusCode}",
            res.StatusCode);

        if (res.IsSuccessStatusCode)
            await NotifyPlaybackChangedAsync();
    }

    // ---------------------------------------------------------
    // The in-browser web player ("SpotifyBlazor Web Player"), set by WebPlayerService.
    // Play goes there unless the user has picked another device in the device menu.
    // ---------------------------------------------------------
    private string? _fallbackDeviceId;
    private TaskCompletionSource<string?> _webPlayerSettled = NewSettledSource();

    public string? FallbackDeviceId
    {
        get => _fallbackDeviceId;
        set
        {
            _fallbackDeviceId = value;
            if (value != null)
            {
                FallbackDeviceError = null;
                _webPlayerSettled.TrySetResult(value);
            }
            else if (_webPlayerSettled.Task.IsCompleted)
            {
                _webPlayerSettled = NewSettledSource();
            }
        }
    }

    // Why the web player can't play (no Premium, DRM blocked, …); null while it's fine or still loading
    public string? FallbackDeviceError { get; private set; }

    public void SetFallbackDeviceError(string message)
    {
        _fallbackDeviceId = null;
        FallbackDeviceError = message;
        _webPlayerSettled.TrySetResult(null);   // stop anyone waiting for it
    }

    private static TaskCompletionSource<string?> NewSettledSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The web player's device id, waiting a few seconds if it's still loading (right after start-up)
    private async Task<string?> WaitForWebPlayerAsync(TimeSpan timeout)
    {
        if (!string.IsNullOrEmpty(_fallbackDeviceId))
            return _fallbackDeviceId;

        if (FallbackDeviceError != null)
            return null;

        var settled = _webPlayerSettled.Task;
        var winner = await Task.WhenAny(settled, Task.Delay(timeout));
        return winner == settled ? settled.Result : null;
    }

    // PUT /me/player/play. Follows Spotify's active device, so moving playback to a phone (in the
    // Spotify app or our device menu) sticks. With no other active device it goes to the browser's
    // web player; if that can't play either, Spotify picks (or 404s).
    private async Task<HttpResponseMessage> SendPlayAsync(object? body)
    {
        var active = (await GetNowPlayingAsync())?.Device;

        if (active is { IsActive: true, IsRestricted: false } &&
            !string.IsNullOrEmpty(active.Id) && active.Id != _fallbackDeviceId)
        {
            _logger.LogInformation("Play: following the active device {Device}", active.Name);
            return await SendPlayRequestAsync(body, active.Id);
        }

        var webPlayerId = await WaitForWebPlayerAsync(TimeSpan.FromSeconds(8));
        if (webPlayerId != null)
            return await SendPlayRequestAsync(body, webPlayerId);

        _logger.LogInformation("Play: web player unavailable, letting Spotify pick the device");

        // No device named: Spotify uses the active one, or 404s if there's none.
        // That 404 is handled here, so keep it out of the generic error toasts.
        var res = await SendPlayRequestAsync(body, null, quietNotFound: true);

        if (res.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            if (!string.IsNullOrEmpty(_fallbackDeviceId))
            {
                _logger.LogInformation("Play: no active device, falling back to web player");
                return await SendPlayRequestAsync(body, _fallbackDeviceId);
            }

            _notifications.ShowWarning("No device to play on",
                FallbackDeviceError != null
                    ? $"This browser can't play: {FallbackDeviceError} Open Spotify on another device and try again."
                    : "The browser player isn't ready yet. Try again in a moment, or open Spotify on another device.",
                key: "play|no-device");
        }

        return res;
    }

    private Task<HttpResponseMessage> SendPlayRequestAsync(object? body, string? deviceId, bool quietNotFound = false)
    {
        var url = "https://api.spotify.com/v1/me/player/play";
        if (!string.IsNullOrEmpty(deviceId))
            url += $"?device_id={Uri.EscapeDataString(deviceId)}";

        var req = new HttpRequestMessage(HttpMethod.Put, url);

        if (quietNotFound)
            req.Options.Set(ErrorNotificationHandler.QuietNotFound, true);

        if (body != null)
            req.Content = JsonContent.Create(body, body.GetType());

        if (!string.IsNullOrEmpty(AccessToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        return _http.SendAsync(req);
    }

    public async Task PlayAsync()
    {
        _logger.LogInformation("PlayAsync: Resuming playback");

        await RefreshIfNeededAsync();

        // Play buttons decide play vs pause from cached state, which can be up to 10s old.
        // Resuming a player that's already playing gets 403 "Restriction violated", so check first.
        var state = await GetNowPlayingAsync();
        if (state?.IsPlaying == true)
        {
            _logger.LogInformation("PlayAsync: Already playing, nothing to resume");
            await NotifyPlaybackChangedAsync();
            return;
        }

        // A device with nothing loaded (e.g. the desktop app just opened) has no track to resume;
        // Spotify flags that with disallows.resuming, and a bare play there also gets the 403
        if (state?.Item == null && state?.Actions?.Disallows?.Resuming == true)
        {
            _logger.LogInformation("PlayAsync: Nothing loaded on {Device}", state.Device?.Name);
            _notifications.ShowWarning("Nothing to resume",
                $"Nothing is loaded on {state.Device?.Name ?? "this device"}. Pick a song to start playing.",
                key: "play|nothing-loaded");
            return;
        }

        var res = await SendPlayAsync(null);

        _logger.LogInformation("PlayAsync: Response {StatusCode}", res.StatusCode);

        await NotifyPlaybackChangedAsync();
    }

    public async Task PlayTrackAsync(string trackUri)
    {
        _logger.LogInformation(
            "PlayTrackAsync: Playing track {TrackUri}",
            trackUri);

        await RefreshIfNeededAsync();

        var body = new
        {
            uris = new[] { trackUri }
        };

        var res = await SendPlayAsync(body);

        _logger.LogInformation(
            "PlayTrackAsync: Response {StatusCode}",
            res.StatusCode);

        if (res.IsSuccessStatusCode)
        {
            await Task.Delay(250);
            await NotifyPlaybackChangedAsync();
        }
    }

    public async Task PlayTrackInContextAsync(string contextUri, int trackIndex)
    {
        _logger.LogInformation(
            "PlayTrackInContextAsync: Playing track {TrackIndex} in context {ContextUri}",
            trackIndex,
            contextUri);

        await RefreshIfNeededAsync();

        var body = new
        {
            context_uri = contextUri,
            offset = new
            {
                position = trackIndex
            },
            position_ms = 0
        };

        var res = await SendPlayAsync(body);

        _logger.LogInformation(
            "PlayTrackInContextAsync: Response {StatusCode}",
            res.StatusCode);

        if (res.IsSuccessStatusCode)
        {
            await Task.Delay(250);
            await NotifyPlaybackChangedAsync();
        }
    }

    // Play a specific track inside a context (album/playlist) by URI, so next/previous work.
    // Safer than a position index for multi-disc albums, where track numbers restart per disc.
    public async Task PlayTrackInContextAsync(string contextUri, string trackUri)
    {
        _logger.LogInformation(
            "PlayTrackInContextAsync: Playing {TrackUri} in context {ContextUri}",
            trackUri,
            contextUri);

        await RefreshIfNeededAsync();

        var body = new
        {
            context_uri = contextUri,
            offset = new { uri = trackUri },
            position_ms = 0
        };

        var res = await SendPlayAsync(body);

        _logger.LogInformation(
            "PlayTrackInContextAsync: Response {StatusCode}",
            res.StatusCode);

        if (res.IsSuccessStatusCode)
        {
            await Task.Delay(250);
            await NotifyPlaybackChangedAsync();
        }
    }

    public async Task<SpotifyLikedSongs?> GetLikedSongsAsync(int offset = 0, int limit = 50)
    {
        _logger.LogInformation("GetLikedSongsAsync: Fetching liked songs offset={Offset} limit={Limit}",
            offset, limit);

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.spotify.com/v1/me/tracks?limit={limit}&offset={offset}");

        if (!string.IsNullOrEmpty(AccessToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        _logger.LogInformation("GetLikedSongsAsync: Response {StatusCode}", res.StatusCode);

        if (!res.IsSuccessStatusCode)
            return null;

        return await res.Content.ReadFromJsonAsync<SpotifyLikedSongs>();
    }

    public async Task<SpotifyAlbum> GetAlbumAsync(string albumId)
    {
        _logger.LogInformation("GetAlbumAsync: Fetching album {AlbumId}", albumId);

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.spotify.com/v1/albums/{albumId}");

        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        _logger.LogInformation("GetAlbumAsync: Response {StatusCode}", res.StatusCode);

        res.EnsureSuccessStatusCode();

        var json = await res.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<SpotifyAlbum>(json)!;
    }

    // Spotify refuses the top-tracks endpoint (403) for apps in development mode; once it has,
    // go straight to search for the rest of the visit
    private bool _topTracksRefused;

    // The artist's most popular songs (up to 10). Spotify's top-tracks list when this app may use
    // it, otherwise the best search matches for the artist's name that are really theirs.
    // Empty if neither answers, so the artist page can just leave the section out.
    public async Task<List<SpotifyTrack>> GetArtistTopTracksAsync(string artistId, string? artistName)
    {
        await RefreshIfNeededAsync();

        try
        {
            if (!_topTracksRefused)
            {
                var req = new HttpRequestMessage(HttpMethod.Get,
                    $"https://api.spotify.com/v1/artists/{artistId}/top-tracks?market=from_token");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
                req.Options.Set(ErrorNotificationHandler.QuietForbidden, true);   // search covers it

                var res = await _http.SendAsync(req);

                if (res.IsSuccessStatusCode)
                {
                    var top = await res.Content.ReadFromJsonAsync<SpotifyTopTracks>();
                    return top?.Tracks?.Where(t => t != null).ToList() ?? new();
                }

                _logger.LogInformation("GetArtistTopTracksAsync: top-tracks answered {StatusCode}, using search", res.StatusCode);
                _topTracksRefused = res.StatusCode == System.Net.HttpStatusCode.Forbidden;
            }

            if (string.IsNullOrWhiteSpace(artistName))
                return new();

            var url = "https://api.spotify.com/v1/search?type=track&limit=10&market=from_token&q=" +
                      Uri.EscapeDataString($"artist:\"{artistName}\"");

            var search = new HttpRequestMessage(HttpMethod.Get, url);
            search.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

            var found = await _http.SendAsync(search);
            if (!found.IsSuccessStatusCode)
                return new();

            var json = await found.Content.ReadFromJsonAsync<JsonElement>();
            if (!json.TryGetProperty("tracks", out var tracks) || !tracks.TryGetProperty("items", out var items))
                return new();

            // Search also finds other artists with a similar name: keep only this artist's songs
            return (items.Deserialize<List<SpotifyTrack>>() ?? new())
                .Where(t => t?.Artists?.Any(a => a.Id == artistId) == true)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GetArtistTopTracksAsync failed");
            return new();
        }
    }

    // Plays a list of tracks starting at one of them, so next/previous move through the list
    public async Task PlayTracksAsync(IReadOnlyList<string> trackUris, int startIndex)
    {
        await RefreshIfNeededAsync();

        var body = new
        {
            uris = trackUris,
            offset = new { position = startIndex },
            position_ms = 0
        };

        var res = await SendPlayAsync(body);

        if (res.IsSuccessStatusCode)
        {
            await Task.Delay(250);
            await NotifyPlaybackChangedAsync();
        }
    }

    public async Task<SpotifyArtistFull?> GetArtistAsync(string artistId)
    {
        _logger.LogInformation("GetArtistAsync: Fetching artist {ArtistId}", artistId);

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.spotify.com/v1/artists/{artistId}?market=US");

        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        _logger.LogInformation("GetArtistAsync: Response {StatusCode}", res.StatusCode);

        if (!res.IsSuccessStatusCode)
            return null;

        return await res.Content.ReadFromJsonAsync<SpotifyArtistFull>();
    }





    // All updated SpotifyAuthService methods with logging

    public async Task<SpotifyPaging<SpotifyAlbum>> GetArtistAlbumsAsync(
        string artistId,
        int limit = 20,
        int offset = 0)
    {
        _logger.LogInformation("GetArtistAlbumsAsync: artistId={ArtistId}, limit={Limit}, offset={Offset}",
            artistId, limit, offset);

        await RefreshIfNeededAsync();

        var url =
            $"https://api.spotify.com/v1/artists/{artistId}/albums" +
            $"?include_groups=album,single,compilation,appears_on" +
            $"&limit={limit}&offset={offset}";

        _logger.LogInformation("GetArtistAlbumsAsync: GET {Url}", url);

        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var start = DateTime.UtcNow;
        var res = await _http.SendAsync(req);

        _logger.LogInformation("GetArtistAlbumsAsync: Response {StatusCode} in {ElapsedMs}ms",
            res.StatusCode,
            (DateTime.UtcNow - start).TotalMilliseconds);

        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync();
            _logger.LogWarning("GetArtistAlbumsAsync: Spotify error body={Body}", body);
            return null;
        }

        return await res.Content.ReadFromJsonAsync<SpotifyPaging<SpotifyAlbum>>();
    }

    public async Task<SpotifyPaging<SpotifyTrack>> GetAlbumTracksAsync(string albumId)
    {
        _logger.LogInformation("GetAlbumTracksAsync: albumId={AlbumId}", albumId);

        await RefreshIfNeededAsync();

        var url = $"https://api.spotify.com/v1/albums/{albumId}/tracks?limit=50";
        _logger.LogInformation("GetAlbumTracksAsync: GET {Url}", url);

        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var start = DateTime.UtcNow;
        var res = await _http.SendAsync(req);

        _logger.LogInformation("GetAlbumTracksAsync: Response {StatusCode} in {ElapsedMs}ms",
            res.StatusCode,
            (DateTime.UtcNow - start).TotalMilliseconds);

        if (!res.IsSuccessStatusCode)
            return new SpotifyPaging<SpotifyTrack>();

        return await res.Content.ReadFromJsonAsync<SpotifyPaging<SpotifyTrack>>();
    }

    public async Task<List<SpotifyAlbum>> GetAllArtistAlbums(string artistId)
    {
        _logger.LogInformation("GetAllArtistAlbums: artistId={ArtistId}", artistId);

        var albums = new List<SpotifyAlbum>();
        int limit = 10;
        int offset = 0;

        while (true)
        {
            _logger.LogInformation("GetAllArtistAlbums: Fetching page offset={Offset}", offset);

            var page = await GetArtistAlbumsAsync(artistId, limit, offset);

            if (page?.Items == null || page.Items.Count == 0)
            {
                _logger.LogInformation("GetAllArtistAlbums: No more items, stopping");
                break;
            }

            albums.AddRange(page.Items);

            offset += limit;

            if (page.Items.Count < limit)
            {
                _logger.LogInformation("GetAllArtistAlbums: Last page reached");
                break;
            }
        }

        _logger.LogInformation("GetAllArtistAlbums: Total albums={Count}", albums.Count);
        return albums;
    }

    public async Task<List<SearchResult>> SearchAsync(string query)
    {
        var results = new List<SearchResult>();

        if (string.IsNullOrWhiteSpace(query))
            return results;

        _logger.LogInformation("SearchAsync: query={Query}", query);

        await RefreshIfNeededAsync();

        var url = $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query)}&type=track,artist,album&limit=10";

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var start = DateTime.UtcNow;
        var response = await _http.SendAsync(request);

        _logger.LogInformation("SearchAsync: Response {StatusCode} in {ElapsedMs}ms",
            response.StatusCode,
            (DateTime.UtcNow - start).TotalMilliseconds);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Spotify search failed: {response.StatusCode}");

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        // Tracks
        results.AddRange(Items(json, "tracks").Select(ParseSearchTrack));

        // Artists
        foreach (var item in Items(json, "artists"))
        {
            results.Add(new SearchResult
            {
                Id = Str(item, "id"),
                Uri = Str(item, "uri"),
                Type = "artist",
                Name = Str(item, "name"),
                ImageUrl = FirstImage(item)
            });
        }

        // Albums
        foreach (var item in Items(json, "albums"))
        {
            var releaseDate = Str(item, "release_date");

            results.Add(new SearchResult
            {
                Id = Str(item, "id"),
                Uri = Str(item, "uri"),
                Type = "album",
                Name = Str(item, "name"),
                ImageUrl = FirstImage(item),
                Artists = ParseArtists(item),
                ReleaseYear = releaseDate.Length >= 4 ? releaseDate[..4] : null
            });
        }

        _logger.LogInformation("SearchAsync: Total results={Count}", results.Count);
        return results;
    }

    // Spotify caps search pages; 50 is the documented maximum, and some apps get 10
    private int _searchPageSize = 50;

    // One page of song results, plus how many Spotify says match in total.
    // Search has no length filter, so the Search page pages through these and filters itself.
    public async Task<(List<SearchResult> Tracks, int Total)> SearchTracksAsync(string query, int offset)
    {
        await RefreshIfNeededAsync();

        while (true)
        {
            var url = $"https://api.spotify.com/v1/search?q={Uri.EscapeDataString(query)}" +
                      $"&type=track&limit={_searchPageSize}&offset={offset}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

            // A smaller page size is retried below, so don't toast a 400 for the larger one
            if (_searchPageSize > 10)
                request.Options.Set(ErrorNotificationHandler.QuietBadRequest, true);

            var response = await _http.SendAsync(request);

            if (response.StatusCode == System.Net.HttpStatusCode.BadRequest && _searchPageSize > 10)
            {
                _logger.LogInformation("SearchTracksAsync: limit {Limit} refused, using 10", _searchPageSize);
                _searchPageSize = 10;
                continue;
            }

            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Spotify search failed: {response.StatusCode}", null, response.StatusCode);

            var json = await response.Content.ReadFromJsonAsync<JsonElement>();

            var total = json.TryGetProperty("tracks", out var tracks) &&
                        tracks.TryGetProperty("total", out var t) && t.ValueKind == JsonValueKind.Number
                ? t.GetInt32()
                : 0;

            return (Items(json, "tracks").Select(ParseSearchTrack).ToList(), total);
        }
    }

    public int SearchPageSize => _searchPageSize;

    private static SearchResult ParseSearchTrack(JsonElement item)
    {
        var album = item.TryGetProperty("album", out var a) ? a : default;

        return new SearchResult
        {
            Id = Str(item, "id"),
            Uri = Str(item, "uri"),
            Type = "track",
            Name = Str(item, "name"),
            ImageUrl = FirstImage(album),
            Artists = ParseArtists(item),
            DurationMs = item.TryGetProperty("duration_ms", out var d) ? d.GetInt32() : 0,
            TrackNumber = item.TryGetProperty("track_number", out var n) ? n.GetInt32() : 0,
            AlbumId = Str(album, "id"),
            AlbumUri = Str(album, "uri"),
            AlbumName = Str(album, "name")
        };
    }

        // --- JSON helpers: Spotify sometimes returns null items or empty image lists ---

        private static IEnumerable<JsonElement> Items(JsonElement root, string section) =>
            root.TryGetProperty(section, out var s) &&
            s.TryGetProperty("items", out var items) &&
            items.ValueKind == JsonValueKind.Array
                ? items.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object)
                : Enumerable.Empty<JsonElement>();

        private static string Str(JsonElement el, string name) =>
            el.ValueKind == JsonValueKind.Object &&
            el.TryGetProperty(name, out var v) &&
            v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : "";

        private static string FirstImage(JsonElement el) =>
            el.ValueKind == JsonValueKind.Object &&
            el.TryGetProperty("images", out var imgs) &&
            imgs.ValueKind == JsonValueKind.Array &&
            imgs.GetArrayLength() > 0
                ? Str(imgs[0], "url")
                : "";

        private static List<SpotifyArtist> ParseArtists(JsonElement el) =>
            el.TryGetProperty("artists", out var arts) && arts.ValueKind == JsonValueKind.Array
                ? arts.EnumerateArray()
                      .Select(x => new SpotifyArtist { Id = Str(x, "id"), Name = Str(x, "name") })
                      .ToList()
                : new List<SpotifyArtist>();

    public async Task<SpotifyPlaylistResponse> GetUserPlaylistsAsync()
    {
        _logger.LogInformation("GetUserPlaylistsAsync: Fetching playlists");

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            "https://api.spotify.com/v1/me/playlists");

        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var start = DateTime.UtcNow;
        var response = await _http.SendAsync(req);

        _logger.LogInformation("GetUserPlaylistsAsync: Response {StatusCode} in {ElapsedMs}ms",
            response.StatusCode,
            (DateTime.UtcNow - start).TotalMilliseconds);

        var raw = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<SpotifyPlaylistResponse>(raw);
    }

    public async Task<SpotifyPlaylist> GetPlaylistAsync(string playlistId)
    {
        _logger.LogInformation("GetPlaylistAsync: playlistId={PlaylistId}", playlistId);

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.spotify.com/v1/playlists/{playlistId}");

        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var start = DateTime.UtcNow;
        var response = await _http.SendAsync(req);

        _logger.LogInformation("GetPlaylistAsync: Response {StatusCode} in {ElapsedMs}ms",
            response.StatusCode,
            (DateTime.UtcNow - start).TotalMilliseconds);

        var raw = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<SpotifyPlaylist>(raw);
    }

    public async Task<List<PlaylistTrackItem>> GetPlaylistTracksAsync(string playlistId)
    {
        _logger.LogInformation("GetPlaylistTracksAsync: playlistId={PlaylistId}", playlistId);

        // Spotify returns 100 songs per page; follow "next" so long playlists load in full
        // (capped so a huge playlist can't keep the page busy forever)
        const int maxPages = 50;

        var items = new List<PlaylistTrackItem>();
        string? url = $"https://api.spotify.com/v1/playlists/{playlistId}/items";

        for (var page = 0; url != null && page < maxPages; page++)
        {
            await RefreshIfNeededAsync();

            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

            var start = DateTime.UtcNow;
            var response = await _http.SendAsync(req);

            _logger.LogInformation("GetPlaylistTracksAsync: page {Page} Response {StatusCode} in {ElapsedMs}ms",
                page,
                response.StatusCode,
                (DateTime.UtcNow - start).TotalMilliseconds);

            if (!response.IsSuccessStatusCode)
                break;

            var raw = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<PlaylistTrackResponse>(raw);

            if (result?.Items == null)
                break;

            items.AddRange(result.Items);
            url = string.IsNullOrEmpty(result.Next) ? null : result.Next;
        }

        return items;
    }

    public async Task<List<SpotifyAlbum>> GetArtistAlbumsFirstPage(string artistId)
    {
        _logger.LogInformation("GetArtistAlbumsFirstPage: artistId={ArtistId}", artistId);

        await RefreshIfNeededAsync();

        var limit = 10;
        var offset = 0;

        var url =
            $"https://api.spotify.com/v1/artists/{artistId}/albums" +
            $"?include_groups=album,single,compilation,appears_on" +
            $"&limit={limit}&offset={offset}";

        _logger.LogInformation("GetArtistAlbumsFirstPage: GET {Url}", url);

        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var start = DateTime.UtcNow;
        var response = await _http.SendAsync(req);

        _logger.LogInformation("GetArtistAlbumsFirstPage: Response {StatusCode} in {ElapsedMs}ms",
            response.StatusCode,
            (DateTime.UtcNow - start).TotalMilliseconds);

        var raw = await response.Content.ReadAsStringAsync();
        var page = JsonSerializer.Deserialize<SpotifyPaging<SpotifyAlbum>>(raw);

        return page?.Items ?? new List<SpotifyAlbum>();
    }

    public async Task<SpotifyPaging<SpotifyAlbum>> GetArtistAlbumsPage(
        string artistId, int offset, int limit)
    {
        _logger.LogInformation("GetArtistAlbumsPage: artistId={ArtistId}, offset={Offset}, limit={Limit}",
            artistId, offset, limit);

        await RefreshIfNeededAsync();

        var url =
            $"https://api.spotify.com/v1/artists/{artistId}/albums" +
            $"?include_groups=album,single,compilation,appears_on" +
            $"&limit={limit}&offset={offset}";

        _logger.LogInformation("GetArtistAlbumsPage: GET {Url}", url);

        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var start = DateTime.UtcNow;
        var response = await _http.SendAsync(req);

        _logger.LogInformation("GetArtistAlbumsPage: Response {StatusCode} in {ElapsedMs}ms",
            response.StatusCode,
            (DateTime.UtcNow - start).TotalMilliseconds);

        var raw = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<SpotifyPaging<SpotifyAlbum>>(raw);
    }

    public async Task<SpotifyPaging<SpotifyAlbum>> GetArtistAlbumsByUrl(string url)
    {
        _logger.LogInformation("GetArtistAlbumsByUrl: GET {Url}", url);

        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var start = DateTime.UtcNow;
        var response = await _http.SendAsync(req);

        _logger.LogInformation("GetArtistAlbumsByUrl: Response {StatusCode} in {ElapsedMs}ms",
            response.StatusCode,
            (DateTime.UtcNow - start).TotalMilliseconds);

        var raw = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<SpotifyPaging<SpotifyAlbum>>(raw);
    }

    public void ApplyJwt(string jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt))
            return;

        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", jwt);

        ApiJwt = jwt;
    }

    public async Task<bool> CompleteLoginAsync(string spotifyAccessToken)
    {
        var resp = await _http.PostAsJsonAsync("/api/auth/spotify-login",
            new SpotifyLoginRequest { SpotifyAccessToken = spotifyAccessToken });

        if (!resp.IsSuccessStatusCode)
            return false;

        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var jwt = json.GetProperty("jwt").GetString();

        if (string.IsNullOrWhiteSpace(jwt))
            return false;

        ApplyJwt(jwt);

        await _js.InvokeVoidAsync("localStorage.setItem", "api_jwt", jwt);
        return true;
    }

    public async Task<List<SpotifyDevice>> GetDevicesAsync()
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://api.spotify.com/v1/me/player/devices");

        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", AccessToken);

        var response = await _http.SendAsync(request);

        if (!response.IsSuccessStatusCode)
            return new List<SpotifyDevice>();

        var json = await response.Content.ReadFromJsonAsync<SpotifyDeviceResponse>();
        return json?.Devices ?? new List<SpotifyDevice>();
    }

    public async Task<bool> TransferPlaybackAsync(string deviceId)
    {
        var body = new
        {
            device_ids = new[] { deviceId },
            play = true
        };

        var req = new HttpRequestMessage(
            HttpMethod.Put,
            "https://api.spotify.com/v1/me/player")
        {
            Content = JsonContent.Create(body)
        };

        req.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        if (!res.IsSuccessStatusCode)
            _logger.LogWarning("Transfer playback failed: {StatusCode}", res.StatusCode);

        if (res.IsSuccessStatusCode)
            await NotifyPlaybackChangedAsync();

        return res.IsSuccessStatusCode;
    }


    public async Task<int> GetVolumeAsync()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        // 204 (nothing playing) or an error: fall back to the middle
        if (res.StatusCode != System.Net.HttpStatusCode.OK)
            return 50;

        var json = await res.Content.ReadFromJsonAsync<SpotifyPlayerState>();
        return json?.Device?.VolumePercent ?? 50;
    }


    public async Task SetVolumeAsync(int volume)
    {
        var req = new HttpRequestMessage(
            HttpMethod.Put,
            $"https://api.spotify.com/v1/me/player/volume?volume_percent={volume}");

        req.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", AccessToken);

        // No body and no Content-Type: Spotify rejects this request with one

        var res = await _http.SendAsync(req);

        if (!res.IsSuccessStatusCode)
            _logger.LogWarning("Set volume failed: {StatusCode}", res.StatusCode);
    }


    public async Task<bool> TrySetVolumeAsync(int volume)
    {
        var req = new HttpRequestMessage(
            HttpMethod.Put,
            $"https://api.spotify.com/v1/me/player/volume?volume_percent={volume}");

        req.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        // 204 = success
        // 202 = ignored (unsupported device)
        // 403 = restricted device
        // 404 = no active device
        // 401 = expired token

        return res.StatusCode == System.Net.HttpStatusCode.NoContent;
    }


    public async Task<SpotifyPlayerState?> GetPlayerStateAsync()
    {
        // Polled often, so it only logs failures; never the token or the response itself
        var req = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);

        if (!res.IsSuccessStatusCode)
        {
            _logger.LogWarning("Getting the player state failed: {StatusCode}", res.StatusCode);
            return null;
        }

        var rawJson = await res.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;   // 204: nothing is playing on any device

        try
        {
            return JsonSerializer.Deserialize<SpotifyPlayerState>(rawJson);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't read the player state");
            return null;
        }
    }

    public async Task<SpotifyPlayHistory?> GetRecentlyPlayedAsync(int limit = 50)
    {
        await RefreshIfNeededAsync();

        var url = $"https://api.spotify.com/v1/me/player/recently-played?limit={limit}";
        var req = new HttpRequestMessage(HttpMethod.Get, url);

        if (!string.IsNullOrEmpty(AccessToken))
        {
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        var res = await _http.SendAsync(req);
        if (!res.IsSuccessStatusCode)
            return null;

        return await res.Content.ReadFromJsonAsync<SpotifyPlayHistory>();
    }

    public async Task<SpotifyTrack?> GetTrackAsync(string trackId)
    {
        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.spotify.com/v1/tracks/{trackId}"
        );

        if (!string.IsNullOrEmpty(AccessToken))
        {
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        var res = await _http.SendAsync(req);

        if (!res.IsSuccessStatusCode)
        {
            _logger.LogWarning("GetTrackAsync: Failed to fetch track {TrackId}. Status: {StatusCode}",
                trackId, res.StatusCode);
            return null;
        }

        var track = await res.Content.ReadFromJsonAsync<SpotifyTrack>();

        _logger.LogInformation("GetTrackAsync: Loaded track {TrackName}", track?.Name);

        return track;
    }

    public async Task<SpotifySavedAlbums?> GetSavedAlbumsAsync(int offset = 0, int limit = 50)
    {
        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.spotify.com/v1/me/albums?limit={limit}&offset={offset}");

        if (!string.IsNullOrEmpty(AccessToken))
        {
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        var res = await _http.SendAsync(req);
        if (!res.IsSuccessStatusCode)
            return null;

        return await res.Content.ReadFromJsonAsync<SpotifySavedAlbums>();
    }

    public async Task<SpotifySavedShows?> GetSavedShowsAsync(int offset = 0, int limit = 50)
    {
        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.spotify.com/v1/me/shows?limit={limit}&offset={offset}");

        if (!string.IsNullOrEmpty(AccessToken))
        {
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        var res = await _http.SendAsync(req);
        if (!res.IsSuccessStatusCode)
            return null;

        return await res.Content.ReadFromJsonAsync<SpotifySavedShows>();
    }

    public async Task<SpotifyShow?> GetShowAsync(string showId)
    {
        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.spotify.com/v1/shows/{showId}");

        if (!string.IsNullOrEmpty(AccessToken))
        {
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        var res = await _http.SendAsync(req);
        if (!res.IsSuccessStatusCode)
            return null;

        return await res.Content.ReadFromJsonAsync<SpotifyShow>();
    }

    public async Task<SpotifyShowEpisodes?> GetShowEpisodesAsync(string showId)
    {
        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.spotify.com/v1/shows/{showId}/episodes?limit=50");

        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);
        if (!res.IsSuccessStatusCode) return null;

        return await res.Content.ReadFromJsonAsync<SpotifyShowEpisodes>();
    }

    public async Task PlayEpisodeAsync(string episodeId)
    {
        await RefreshIfNeededAsync();

        var body = new
        {
            uris = new[] { $"spotify:episode:{episodeId}" }
        };

        var res = await SendPlayAsync(body);

        if (res.IsSuccessStatusCode)
            await NotifyPlaybackChangedAsync();
    }

    public async Task<bool> IsFavoriteAsync(string spotifyUri)
    {
        await RefreshIfNeededAsync();

        var url = $"https://api.spotify.com/v1/me/library/contains?uris={Uri.EscapeDataString(spotifyUri)}";

        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var response = await _http.SendAsync(req);
        if (!response.IsSuccessStatusCode)
            return false;

        var result = await response.Content.ReadFromJsonAsync<bool[]>();
        return result?.FirstOrDefault() ?? false;
    }

    public async Task<bool[]> AreFavoritesAsync(IEnumerable<string> spotifyUris)
    {
        await RefreshIfNeededAsync();

        var uris = spotifyUris
            .Where(uri => !string.IsNullOrEmpty(uri))
            .ToList();

        if (uris.Count == 0)
            return Array.Empty<bool>();

        var query = string.Join(
            ",",
            uris.Select(Uri.EscapeDataString));

        var url =
            $"https://api.spotify.com/v1/me/library/contains?uris={query}";

        var req = new HttpRequestMessage(
            HttpMethod.Get,
            url);

        req.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", AccessToken);

        var response = await _http.SendAsync(req);

        if (!response.IsSuccessStatusCode)
            return Array.Empty<bool>();

        return await response.Content.ReadFromJsonAsync<bool[]>()
               ?? Array.Empty<bool>();
    }

    public async Task SaveToLibraryAsync(params string[] spotifyUris)
    {
        await RefreshIfNeededAsync();

        var uriList = string.Join(",", spotifyUris.Select(Uri.EscapeDataString));
        var url = $"https://api.spotify.com/v1/me/library?uris={uriList}";

        var req = new HttpRequestMessage(HttpMethod.Put, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);
        if (res.IsSuccessStatusCode)
            await NotifyLibraryChangedAsync();
    }

    public async Task RemoveFromLibraryAsync(params string[] spotifyUris)
    {
        await RefreshIfNeededAsync();

        var uriList = string.Join(",", spotifyUris.Select(Uri.EscapeDataString));
        var url = $"https://api.spotify.com/v1/me/library?uris={uriList}";

        var req = new HttpRequestMessage(HttpMethod.Delete, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);

        var res = await _http.SendAsync(req);
        if (res.IsSuccessStatusCode)
            await NotifyLibraryChangedAsync();
    }

    private async Task NotifyLibraryChangedAsync()
    {
        if (LibraryChanged == null)
            return;

        foreach (var handler in LibraryChanged.GetInvocationList().Cast<Func<Task>>())
        {
            try
            {
                await handler();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "A page couldn't refresh after the library changed");
            }
        }
    }

    public async Task SetShuffleAsync(bool enabled)
    {
        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(
            HttpMethod.Put,
            $"https://api.spotify.com/v1/me/player/shuffle?state={(enabled ? "true" : "false")}"
        );

        if (!string.IsNullOrEmpty(AccessToken))
        {
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        await _http.SendAsync(req);
    }

    public async Task SetRepeatAsync(string mode)
    {
        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(
            HttpMethod.Put,
            $"https://api.spotify.com/v1/me/player/repeat?state={mode}"
        );

        if (!string.IsNullOrEmpty(AccessToken))
        {
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        await _http.SendAsync(req);
    }

    public async Task RaisePlaybackChangedAsync()
    {
        await NotifyPlaybackChangedAsync();
    }

    // Playback changes arrive in bursts: the browser player fires several state events
    // per action, and our own play/skip commands notify too. Each notification makes
    // listeners call Spotify (now playing, favorites, queue...), so collapse bursts into
    // one refresh, at most one per PlaybackRefreshGap, always shortly after the last change.
    private static readonly TimeSpan PlaybackRefreshDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan PlaybackRefreshGap = TimeSpan.FromSeconds(2);
    private bool _playbackRefreshQueued;
    private DateTime _lastPlaybackRefresh = DateTime.MinValue;

    // Schedules the refresh and returns right away, so play/skip commands don't wait on it
    public Task NotifyPlaybackChangedAsync()
    {
        // A refresh is already scheduled and will reflect this change too
        if (OnPlaybackChanged == null || _playbackRefreshQueued)
            return Task.CompletedTask;

        _playbackRefreshQueued = true;
        _ = RunPlaybackRefreshAsync();
        return Task.CompletedTask;
    }

    private async Task RunPlaybackRefreshAsync()
    {
        var sinceLast = DateTime.UtcNow - _lastPlaybackRefresh;
        var delay = PlaybackRefreshGap - sinceLast;
        if (delay < PlaybackRefreshDelay)
            delay = PlaybackRefreshDelay;

        await Task.Delay(delay);

        _playbackRefreshQueued = false;
        _lastPlaybackRefresh = DateTime.UtcNow;

        if (OnPlaybackChanged == null)
            return;

        foreach (var handler in OnPlaybackChanged.GetInvocationList())
        {
            if (handler is Func<Task> callback)
            {
                try
                {
                    await callback();
                }
                catch (Exception ex)
                {
                    // Nobody awaits this background refresh, so log instead of losing the error
                    _logger.LogWarning("Playback refresh handler failed: {Message}", ex.Message);
                }
            }
        }
    }

    public async Task<SpotifyQueueResponse?> GetQueueAsync()
    {
        await RefreshIfNeededAsync();

        var req = new HttpRequestMessage(
            HttpMethod.Get,
            "https://api.spotify.com/v1/me/player/queue");

        if (!string.IsNullOrEmpty(AccessToken))
        {
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        var res = await _http.SendAsync(req);

        if (!res.IsSuccessStatusCode)
        {
            _logger.LogWarning(
                "GetQueueAsync: Response {StatusCode}",
                res.StatusCode);

            return null;
        }

        return await res.Content.ReadFromJsonAsync<SpotifyQueueResponse>();
    }

    public async Task<bool> AddToQueueAsync(string uri)
    {
        await RefreshIfNeededAsync();

        var url =
            $"https://api.spotify.com/v1/me/player/queue?uri={Uri.EscapeDataString(uri)}";

        var req = new HttpRequestMessage(
            HttpMethod.Post,
            url);

        if (!string.IsNullOrEmpty(AccessToken))
        {
            req.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", AccessToken);
        }

        var res = await _http.SendAsync(req);

        _logger.LogInformation(
            "AddToQueueAsync: Response {StatusCode}",
            res.StatusCode);

        if (res.IsSuccessStatusCode)
        {
            await NotifyPlaybackChangedAsync();
            return true;
        }

        return false;
    }

}
