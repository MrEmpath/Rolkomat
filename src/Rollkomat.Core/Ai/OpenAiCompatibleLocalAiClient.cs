using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Rollkomat.Core.Configuration;

namespace Rollkomat.Core.Ai;

/// <summary>
/// OpenAI-compatible HTTP client for LM Studio and compatible local/online inference servers.
/// Supports LM Studio native model lifecycle endpoints (/api/v1/models, /api/v1/models/load, /api/v1/models/unload)
/// for automatic VRAM-safe model switching alongside standard OpenAI /v1/chat/completions requests.
/// Attaches an Authorization: Bearer header per request only when an API token is configured.
/// </summary>
public sealed class OpenAiCompatibleLocalAiClient : ILocalAiClient
{
    private static readonly string[] UnsupportedSeedIndicators =
    [
        "unknown name",
        "cannot find field",
        "unrecognized request argument",
        "extra inputs are not permitted",
        "unknown field",
        "unknown parameter",
        "unsupported parameter",
        "unsupported field",
        "additional properties are not allowed",
        "not supported",
        "not allowed"
    ];

    private readonly HttpClient _httpClient;

    // Caches normalized chat/completions endpoint keys that rejected the optional OpenAI "seed" field
    // during this session so subsequent requests omit "seed" immediately without extra HTTP 400 round-trips.
    private readonly ConcurrentDictionary<string, byte> _seedUnsupportedEndpoints = new(StringComparer.OrdinalIgnoreCase);

    public OpenAiCompatibleLocalAiClient(HttpClient httpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    /// <inheritdoc />
    public async Task<LocalAiConnectionResult> TestConnectionAndListModelsAsync(
        LocalAiUserSettings settings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            // Prefer LM Studio native /api/v1/models so both loaded and downloaded-but-unloaded models appear.
            NativeModelsQueryResult nativeQuery = await QueryNativeModelsAsync(settings, cancellationToken);
            if (nativeQuery.IsAuthenticationFailure)
            {
                return new LocalAiConnectionResult(
                    IsSuccess: false,
                    Models: Array.Empty<string>(),
                    Message: $"Authentication failed ({nativeQuery.StatusCode}). Check your LM Studio API Bearer Token.",
                    StatusCode: nativeQuery.StatusCode);
            }

            if (nativeQuery.IsSupported && nativeQuery.IsSuccess)
            {
                IReadOnlyList<string> modelIds = nativeQuery.Models.Select(m => m.Id).ToArray();
                int loadedCount = nativeQuery.Models.Count(m => m.IsLoaded);
                string message = modelIds.Count > 0
                    ? $"Connected to LM Studio. Found {modelIds.Count} local model(s) ({loadedCount} currently loaded; auto model switching enabled)."
                    : "Connected to LM Studio, but no local models are installed yet.";

                return new LocalAiConnectionResult(
                    IsSuccess: true,
                    Models: modelIds,
                    Message: message,
                    StatusCode: nativeQuery.StatusCode,
                    DetailedModels: nativeQuery.Models,
                    SupportsNativeModelManagement: true);
            }

            // Fall back to standard OpenAI /v1/models for older LM Studio versions or alternative servers (Ollama, llama.cpp).
            return await QueryOpenAiModelsAsync(settings, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new LocalAiConnectionResult(
                IsSuccess: false,
                Models: Array.Empty<string>(),
                Message: $"Connection to local AI server at '{settings.BaseUrl}' timed out.");
        }
        catch (HttpRequestException ex)
        {
            return new LocalAiConnectionResult(
                IsSuccess: false,
                Models: Array.Empty<string>(),
                Message: $"Cannot reach local AI server at '{settings.BaseUrl}': {ex.Message}");
        }
        catch (Exception ex)
        {
            return new LocalAiConnectionResult(
                IsSuccess: false,
                Models: Array.Empty<string>(),
                Message: $"Unexpected error while testing local AI connection: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<RemoteEndpointCheckResult> QueryRemoteModelsAsync(
        string baseUrl,
        string apiBearerToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new RemoteEndpointCheckResult(
                IsSuccess: false,
                CatalogModels: Array.Empty<RemoteCatalogModelInfo>(),
                Message: "Base URL is required.");
        }

        try
        {
            Uri endpoint = BuildEndpointUri(baseUrl, "models");
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            ApplyOptionalBearerToken(request, apiBearerToken);
            ApplyProviderHeaders(request, endpoint);

            using HttpResponseMessage response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            string body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new RemoteEndpointCheckResult(
                    IsSuccess: false,
                    CatalogModels: Array.Empty<RemoteCatalogModelInfo>(),
                    Message: $"Auth error ({(int)response.StatusCode}). Check API Token.",
                    StatusCode: (int)response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new RemoteEndpointCheckResult(
                    IsSuccess: false,
                    CatalogModels: Array.Empty<RemoteCatalogModelInfo>(),
                    Message: $"HTTP {(int)response.StatusCode}: {Truncate(body, 160)}",
                    StatusCode: (int)response.StatusCode);
            }

            if (!TryParseRemoteCatalogModels(body, out IReadOnlyList<RemoteCatalogModelInfo> catalog))
            {
                return new RemoteEndpointCheckResult(
                    IsSuccess: false,
                    CatalogModels: Array.Empty<RemoteCatalogModelInfo>(),
                    Message: "Endpoint returned unexpected /models JSON format.",
                    StatusCode: (int)response.StatusCode);
            }

            string summary = catalog.Count > 0
                ? $"OK ({catalog.Count} models)"
                : "Connected (0 models listed)";

            return new RemoteEndpointCheckResult(
                IsSuccess: true,
                CatalogModels: catalog,
                Message: summary,
                StatusCode: (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new RemoteEndpointCheckResult(
                IsSuccess: false,
                CatalogModels: Array.Empty<RemoteCatalogModelInfo>(),
                Message: "Timed out connecting to endpoint.");
        }
        catch (HttpRequestException ex)
        {
            return new RemoteEndpointCheckResult(
                IsSuccess: false,
                CatalogModels: Array.Empty<RemoteCatalogModelInfo>(),
                Message: $"Offline: {Truncate(ex.Message, 140)}");
        }
        catch (Exception ex)
        {
            return new RemoteEndpointCheckResult(
                IsSuccess: false,
                CatalogModels: Array.Empty<RemoteCatalogModelInfo>(),
                Message: $"Error: {Truncate(ex.Message, 140)}");
        }
    }

    /// <inheritdoc />
    public async Task<ModelGuardResult> EnsurePreferredModelLoadedAsync(
        LocalAiUserSettings settings,
        string preferredModelId,
        IProgress<string>? statusProgress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string targetModel = preferredModelId?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetModel))
        {
            return new ModelGuardResult(
                IsReady: false,
                ActiveModelId: string.Empty,
                SwitchedModels: false,
                UnloadedInstanceIds: Array.Empty<string>(),
                Message: "No preferred model ID is configured in LM Studio Settings for this module.");
        }

        statusProgress?.Report($"Model Guard: checking whether '{targetModel}' is loaded in LM Studio...");

        var unloaded = new List<string>();
        try
        {
            NativeModelsQueryResult nativeQuery = await QueryNativeModelsAsync(settings, cancellationToken);

            if (nativeQuery.IsAuthenticationFailure)
            {
                throw new LocalAiAuthenticationException(
                    $"LM Studio rejected authentication ({nativeQuery.StatusCode}). Verify your API Bearer Token in Settings.",
                    nativeQuery.StatusCode ?? 401);
            }

            // If native /api/v1/models is unavailable, check standard /v1/models so compatible servers still validate the active model.
            if (!nativeQuery.IsSupported)
            {
                LocalAiConnectionResult openAiResult = await QueryOpenAiModelsAsync(settings, cancellationToken);
                if (!openAiResult.IsSuccess)
                {
                    return new ModelGuardResult(
                        IsReady: false,
                        ActiveModelId: string.Empty,
                        SwitchedModels: false,
                        UnloadedInstanceIds: Array.Empty<string>(),
                        Message: openAiResult.Message);
                }

                string? matchedOpenAi = openAiResult.Models.FirstOrDefault(
                    m => string.Equals(m, targetModel, StringComparison.OrdinalIgnoreCase));

                if (matchedOpenAi is not null)
                {
                    return new ModelGuardResult(
                        IsReady: true,
                        ActiveModelId: matchedOpenAi,
                        SwitchedModels: false,
                        UnloadedInstanceIds: Array.Empty<string>(),
                        Message: $"Model '{matchedOpenAi}' is available on server (native LM Studio load/unload API not exposed).");
                }

                return new ModelGuardResult(
                    IsReady: false,
                    ActiveModelId: string.Empty,
                    SwitchedModels: false,
                    UnloadedInstanceIds: Array.Empty<string>(),
                    Message: $"Preferred model '{targetModel}' is not currently loaded, and this server does not expose LM Studio's /api/v1/models/load endpoint. Load '{targetModel}' manually.");
            }

            if (!nativeQuery.IsSuccess)
            {
                return new ModelGuardResult(
                    IsReady: false,
                    ActiveModelId: string.Empty,
                    SwitchedModels: false,
                    UnloadedInstanceIds: Array.Empty<string>(),
                    Message: $"LM Studio /api/v1/models returned HTTP {nativeQuery.StatusCode}: {nativeQuery.ErrorDetail}");
            }

            LocalAiModelInfo? preferredEntry = FindMatchingModel(nativeQuery.Models, targetModel);
            if (preferredEntry is null)
            {
                return new ModelGuardResult(
                    IsReady: false,
                    ActiveModelId: string.Empty,
                    SwitchedModels: false,
                    UnloadedInstanceIds: Array.Empty<string>(),
                    Message: $"Preferred model '{targetModel}' was not found in LM Studio. Click 'Test Connection & Load Models' in Settings to pick an installed model.");
            }

            var conflictingInstances = new List<string>();
            foreach (LocalAiModelInfo model in nativeQuery.Models)
            {
                if (string.Equals(model.Id, preferredEntry.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (string instanceId in model.LoadedInstanceIds)
                {
                    if (!string.IsNullOrWhiteSpace(instanceId) &&
                        !conflictingInstances.Contains(instanceId, StringComparer.OrdinalIgnoreCase))
                    {
                        conflictingInstances.Add(instanceId);
                    }
                }
            }

            // Fast path: preferred model is already loaded and no other model is holding GPU VRAM.
            if (preferredEntry.IsLoaded && conflictingInstances.Count == 0)
            {
                string activeInstance = preferredEntry.LoadedInstanceIds.FirstOrDefault() ?? preferredEntry.Id;
                string readyMsg = $"Model Guard: preferred model '{activeInstance}' is already loaded in LM Studio.";
                statusProgress?.Report(readyMsg);
                return new ModelGuardResult(
                    IsReady: true,
                    ActiveModelId: activeInstance,
                    SwitchedModels: false,
                    UnloadedInstanceIds: Array.Empty<string>(),
                    Message: readyMsg);
            }

            // Unload conflicting model instances first to protect consumer GPUs (for example, RTX 3060 12 GB VRAM).
            foreach (string instanceId in conflictingInstances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                statusProgress?.Report($"Model Guard: unloading '{instanceId}' from LM Studio VRAM...");

                (bool unloadOk, string unloadError, int? unloadStatus) = await UnloadModelInstanceAsync(
                    settings,
                    instanceId,
                    cancellationToken);

                if (unloadStatus is 401 or 403)
                {
                    throw new LocalAiAuthenticationException(
                        $"LM Studio rejected authentication while unloading '{instanceId}' ({unloadStatus}).",
                        unloadStatus.Value);
                }

                if (!unloadOk)
                {
                    return new ModelGuardResult(
                        IsReady: false,
                        ActiveModelId: string.Empty,
                        SwitchedModels: unloaded.Count > 0,
                        UnloadedInstanceIds: unloaded,
                        Message: $"Failed to unload conflicting model instance '{instanceId}' from LM Studio: {unloadError}");
                }

                unloaded.Add(instanceId);
            }

            string loadedInstanceId = preferredEntry.LoadedInstanceIds.FirstOrDefault() ?? preferredEntry.Id;

            // Load preferred model if not already resident in memory.
            if (!preferredEntry.IsLoaded)
            {
                cancellationToken.ThrowIfCancellationRequested();
                statusProgress?.Report($"Model Guard: loading preferred model '{preferredEntry.Id}' into LM Studio...");

                (bool loadOk, string? returnedInstanceId, string loadError, int? loadStatus) = await LoadModelAsync(
                    settings,
                    preferredEntry.Id,
                    cancellationToken);

                if (loadStatus is 401 or 403)
                {
                    throw new LocalAiAuthenticationException(
                        $"LM Studio rejected authentication while loading '{preferredEntry.Id}' ({loadStatus}).",
                        loadStatus.Value);
                }

                if (!loadOk)
                {
                    return new ModelGuardResult(
                        IsReady: false,
                        ActiveModelId: string.Empty,
                        SwitchedModels: unloaded.Count > 0,
                        UnloadedInstanceIds: unloaded,
                        Message: $"Failed to load preferred model '{preferredEntry.Id}' in LM Studio: {loadError}");
                }

                if (!string.IsNullOrWhiteSpace(returnedInstanceId))
                {
                    loadedInstanceId = returnedInstanceId;
                }
            }

            string switchedMessage = unloaded.Count > 0
                ? $"Model Guard: unloaded {unloaded.Count} model(s) and loaded preferred model '{loadedInstanceId}'."
                : $"Model Guard: loaded preferred model '{loadedInstanceId}' in LM Studio.";
            statusProgress?.Report(switchedMessage);

            return new ModelGuardResult(
                IsReady: true,
                ActiveModelId: loadedInstanceId,
                SwitchedModels: true,
                UnloadedInstanceIds: unloaded,
                Message: switchedMessage);
        }
        catch (LocalAiAuthenticationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ModelGuardResult(
                IsReady: false,
                ActiveModelId: string.Empty,
                SwitchedModels: unloaded.Count > 0,
                UnloadedInstanceIds: unloaded,
                Message: $"LM Studio timed out while checking or loading preferred model '{targetModel}'.");
        }
        catch (HttpRequestException ex)
        {
            return new ModelGuardResult(
                IsReady: false,
                ActiveModelId: string.Empty,
                SwitchedModels: unloaded.Count > 0,
                UnloadedInstanceIds: unloaded,
                Message: $"Network error communicating with LM Studio at '{settings.BaseUrl}': {ex.Message}");
        }
        catch (Exception ex)
        {
            return new ModelGuardResult(
                IsReady: false,
                ActiveModelId: string.Empty,
                SwitchedModels: unloaded.Count > 0,
                UnloadedInstanceIds: unloaded,
                Message: $"Unexpected Model Guard error while preparing '{targetModel}': {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<LocalAiTextCompletion> AnalyzeFrameWithMetadataAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        byte[] jpegImageBytes,
        CancellationToken cancellationToken,
        string? modelIdOverride = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(jpegImageBytes);

        if (jpegImageBytes.Length == 0)
        {
            throw new ArgumentException("JPEG image payload cannot be empty.", nameof(jpegImageBytes));
        }

        string activeModel = !string.IsNullOrWhiteSpace(modelIdOverride)
            ? modelIdOverride.Trim()
            : settings.EffectiveModule1ModelId;

        string base64Image = Convert.ToBase64String(jpegImageBytes);
        string dataUrl = $"data:image/jpeg;base64,{base64Image}";

        object payload = new
        {
            model = activeModel,
            temperature = 0.2,
            messages = new object[]
            {
                new
                {
                    role = "system",
                    content = systemPrompt
                },
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = userMessage },
                        new
                        {
                            type = "image_url",
                            image_url = new { url = dataUrl }
                        }
                    }
                }
            }
        };

        return await SendChatCompletionWithMetadataAsync(settings, payload, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string> AnalyzeFrameRawAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        byte[] jpegImageBytes,
        CancellationToken cancellationToken,
        string? modelIdOverride = null)
    {
        LocalAiTextCompletion completion = await AnalyzeFrameWithMetadataAsync(
            settings,
            systemPrompt,
            userMessage,
            jpegImageBytes,
            cancellationToken,
            modelIdOverride);

        return completion.Content;
    }

    /// <inheritdoc />
    public async Task<string> CompleteTextRawAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken,
        string? modelIdOverride = null)
    {
        LocalAiTextCompletion completion = await CompleteTextWithMetadataAsync(
            settings,
            systemPrompt,
            userMessage,
            temperature: 0.2,
            cancellationToken,
            modelIdOverride,
            seed: null);

        return completion.Content;
    }

    /// <inheritdoc />
    public async Task<LocalAiTextCompletion> CompleteTextWithMetadataAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        double temperature,
        CancellationToken cancellationToken,
        string? modelIdOverride = null,
        int? seed = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string activeModel = !string.IsNullOrWhiteSpace(modelIdOverride)
            ? modelIdOverride.Trim()
            : settings.EffectiveModule1ModelId;

        double safeTemp = double.IsFinite(temperature)
            ? Math.Clamp(Math.Round(temperature, 2), ReelVarietyPreset.MinTemperature, ReelVarietyPreset.MaxTemperature)
            : 0.2;

        object[] messages =
        [
            new { role = "system", content = systemPrompt },
            new { role = "user", content = userMessage }
        ];

        Uri endpoint = BuildEndpointUri(settings.BaseUrl, "chat/completions");
        string capabilityKey = GetEndpointCapabilityKey(endpoint);
        bool includeSeed = seed.HasValue &&
            !ShouldProactivelyOmitSeed(endpoint) &&
            !_seedUnsupportedEndpoints.ContainsKey(capabilityKey);

        object payload = BuildTextChatCompletionPayload(activeModel, safeTemp, messages, includeSeed ? seed : null);
        if (!includeSeed)
        {
            return await SendChatCompletionWithMetadataAsync(settings, payload, cancellationToken, endpoint);
        }

        try
        {
            return await SendChatCompletionWithMetadataAsync(settings, payload, cancellationToken, endpoint);
        }
        catch (ChatCompletionHttpException ex) when (IsUnsupportedSeedBadRequest(ex.StatusCode, ex.ResponseBody))
        {
            // Strict OpenAI-compatible providers may reject the optional "seed" field with HTTP 400.
            // Cache the endpoint for this session and retry once without "seed".
            _seedUnsupportedEndpoints.TryAdd(capabilityKey, 0);
            object fallbackPayload = BuildTextChatCompletionPayload(activeModel, safeTemp, messages, optionalSeed: null);
            return await SendChatCompletionWithMetadataAsync(settings, fallbackPayload, cancellationToken, endpoint);
        }
    }

    private async Task<NativeModelsQueryResult> QueryNativeModelsAsync(
        LocalAiUserSettings settings,
        CancellationToken cancellationToken)
    {
        Uri endpoint = BuildLmStudioNativeEndpointUri(settings.BaseUrl, "api/v1/models");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        ApplyOptionalBearerToken(request, settings.ApiBearerToken);

        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new NativeModelsQueryResult(
                IsSupported: true,
                IsSuccess: false,
                IsAuthenticationFailure: true,
                StatusCode: (int)response.StatusCode,
                Models: Array.Empty<LocalAiModelInfo>(),
                ErrorDetail: Truncate(body, 200));
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            return new NativeModelsQueryResult(
                IsSupported: false,
                IsSuccess: false,
                IsAuthenticationFailure: false,
                StatusCode: (int)response.StatusCode,
                Models: Array.Empty<LocalAiModelInfo>(),
                ErrorDetail: string.Empty);
        }

        if (!response.IsSuccessStatusCode)
        {
            return new NativeModelsQueryResult(
                IsSupported: true,
                IsSuccess: false,
                IsAuthenticationFailure: false,
                StatusCode: (int)response.StatusCode,
                Models: Array.Empty<LocalAiModelInfo>(),
                ErrorDetail: Truncate(body, 200));
        }

        if (!TryParseNativeModelList(body, out IReadOnlyList<LocalAiModelInfo> parsedModels))
        {
            return new NativeModelsQueryResult(
                IsSupported: false,
                IsSuccess: false,
                IsAuthenticationFailure: false,
                StatusCode: (int)response.StatusCode,
                Models: Array.Empty<LocalAiModelInfo>(),
                ErrorDetail: "Unrecognized /api/v1/models JSON shape.");
        }

        return new NativeModelsQueryResult(
            IsSupported: true,
            IsSuccess: true,
            IsAuthenticationFailure: false,
            StatusCode: (int)response.StatusCode,
            Models: parsedModels,
            ErrorDetail: string.Empty);
    }

    private async Task<LocalAiConnectionResult> QueryOpenAiModelsAsync(
        LocalAiUserSettings settings,
        CancellationToken cancellationToken)
    {
        Uri endpoint = BuildEndpointUri(settings.BaseUrl, "models");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        ApplyOptionalBearerToken(request, settings.ApiBearerToken);

        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new LocalAiConnectionResult(
                IsSuccess: false,
                Models: Array.Empty<string>(),
                Message: $"Authentication failed ({(int)response.StatusCode} {response.StatusCode}). Check your LM Studio API Bearer Token.",
                StatusCode: (int)response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            return new LocalAiConnectionResult(
                IsSuccess: false,
                Models: Array.Empty<string>(),
                Message: $"Server returned HTTP {(int)response.StatusCode}: {Truncate(body, 200)}",
                StatusCode: (int)response.StatusCode);
        }

        if (!TryParseOpenAiModelList(body, out IReadOnlyList<string> models))
        {
            return new LocalAiConnectionResult(
                IsSuccess: false,
                Models: Array.Empty<string>(),
                Message: "Server returned malformed JSON from /v1/models.",
                StatusCode: (int)response.StatusCode);
        }

        IReadOnlyList<LocalAiModelInfo> detailed = models
            .Select(id => new LocalAiModelInfo(id, IsLoaded: true, LoadedInstanceIds: [id]))
            .ToArray();

        string message = models.Count > 0
            ? $"Connected successfully. Found {models.Count} model(s) via /v1/models."
            : "Connected successfully, but no models are currently reported by /v1/models. Load a model in LM Studio.";

        return new LocalAiConnectionResult(
            IsSuccess: true,
            Models: models,
            Message: message,
            StatusCode: (int)response.StatusCode,
            DetailedModels: detailed,
            SupportsNativeModelManagement: false);
    }

    private async Task<(bool IsSuccess, string ErrorMessage, int? StatusCode)> UnloadModelInstanceAsync(
        LocalAiUserSettings settings,
        string instanceId,
        CancellationToken cancellationToken)
    {
        Uri endpoint = BuildLmStudioNativeEndpointUri(settings.BaseUrl, "api/v1/models/unload");
        string jsonPayload = JsonSerializer.Serialize(new { instance_id = instanceId });

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };

        ApplyOptionalBearerToken(request, settings.ApiBearerToken);

        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        return response.IsSuccessStatusCode
            ? (true, string.Empty, (int)response.StatusCode)
            : (false, $"HTTP {(int)response.StatusCode}: {Truncate(body, 200)}", (int)response.StatusCode);
    }

    private async Task<(bool IsSuccess, string? LoadedInstanceId, string ErrorMessage, int? StatusCode)> LoadModelAsync(
        LocalAiUserSettings settings,
        string modelKey,
        CancellationToken cancellationToken)
    {
        Uri endpoint = BuildLmStudioNativeEndpointUri(settings.BaseUrl, "api/v1/models/load");
        string jsonPayload = JsonSerializer.Serialize(new { model = modelKey });

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };

        ApplyOptionalBearerToken(request, settings.ApiBearerToken);

        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return (false, null, $"HTTP {(int)response.StatusCode}: {Truncate(body, 200)}", (int)response.StatusCode);
        }

        string? instanceId = TryExtractLoadedInstanceId(body);
        return (true, instanceId, string.Empty, (int)response.StatusCode);
    }

    private async Task<string> SendChatCompletionAsync(
        LocalAiUserSettings settings,
        object payload,
        CancellationToken cancellationToken)
    {
        LocalAiTextCompletion completion = await SendChatCompletionWithMetadataAsync(settings, payload, cancellationToken);
        return completion.Content;
    }

    private async Task<LocalAiTextCompletion> SendChatCompletionWithMetadataAsync(
        LocalAiUserSettings settings,
        object payload,
        CancellationToken cancellationToken,
        Uri? precomputedEndpoint = null)
    {
        Uri endpoint = precomputedEndpoint ?? BuildEndpointUri(settings.BaseUrl, "chat/completions");
        string jsonPayload = JsonSerializer.Serialize(payload);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };

        ApplyOptionalBearerToken(request, settings.ApiBearerToken);
        ApplyProviderHeaders(request, endpoint);

        var stopwatch = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"AI server at '{endpoint.Host}' timed out while generating a completion.");
        }

        using (response)
        {
            string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            stopwatch.Stop();

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new LocalAiAuthenticationException(
                    $"AI server '{endpoint.Host}' rejected authentication ({(int)response.StatusCode}). Verify your API Bearer Token in Settings.",
                    (int)response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ChatCompletionHttpException(
                    response.StatusCode,
                    responseBody,
                    $"AI server '{endpoint.Host}' returned HTTP {(int)response.StatusCode}: {Truncate(responseBody, 300)}");
            }

            return ExtractAssistantCompletion(responseBody, stopwatch.Elapsed.TotalSeconds);
        }
    }

    private static object BuildTextChatCompletionPayload(
        string model,
        double temperature,
        object[] messages,
        int? optionalSeed) =>
        optionalSeed.HasValue
            ? new
            {
                model,
                temperature,
                seed = optionalSeed.Value,
                messages
            }
            : new
            {
                model,
                temperature,
                messages
            };

    /// <summary>
    /// Normalizes a chat/completions endpoint URI into a stable capability-cache key
    /// (scheme, authority, and trimmed path without query or fragment).
    /// </summary>
    internal static string GetEndpointCapabilityKey(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return $"{endpoint.GetLeftPart(UriPartial.Authority)}{endpoint.AbsolutePath.TrimEnd('/')}";
    }

    /// <summary>
    /// Returns true for known OpenAI-compatible hosts that strictly reject the optional "seed" parameter
    /// (such as Google Gemini's generativelanguage.googleapis.com OpenAI compatibility endpoint).
    /// </summary>
    internal static bool ShouldProactivelyOmitSeed(Uri? endpoint)
    {
        if (endpoint is null)
        {
            return false;
        }

        return endpoint.Host.Equals("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase) ||
               endpoint.Host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Detects HTTP 400 responses that specifically indicate the server does not recognize or allow the
    /// optional "seed" field, avoiding false positives on unrelated 400 errors (e.g., invalid model or context limit).
    /// </summary>
    internal static bool IsUnsupportedSeedBadRequest(HttpStatusCode statusCode, string? responseBody)
    {
        if (statusCode != HttpStatusCode.BadRequest || string.IsNullOrWhiteSpace(responseBody))
        {
            return false;
        }

        if (!ContainsStandaloneSeedToken(responseBody))
        {
            return false;
        }

        foreach (string indicator in UnsupportedSeedIndicators)
        {
            if (responseBody.Contains(indicator, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsStandaloneSeedToken(string text)
    {
        int searchIndex = 0;
        while (searchIndex < text.Length)
        {
            int matchIndex = text.IndexOf("seed", searchIndex, StringComparison.OrdinalIgnoreCase);
            if (matchIndex < 0)
            {
                return false;
            }

            bool startBoundary = matchIndex == 0 || !IsWordChar(text[matchIndex - 1]);
            int endIndex = matchIndex + 4;
            bool endBoundary = endIndex == text.Length || !IsWordChar(text[endIndex]);

            if (startBoundary && endBoundary)
            {
                return true;
            }

            searchIndex = matchIndex + 1;
        }

        return false;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>
    /// Builds an OpenAI-compatible endpoint URI. Automatically appends /v1/ when the user configures
    /// only a bare server origin (such as http://127.0.0.1:1234). Preserves /api/v1/ for remote providers
    /// such as OpenRouter (https://openrouter.ai/api/v1), while normalizing loopback /api/v1 to /v1/ for LM Studio.
    /// </summary>
    internal static Uri BuildEndpointUri(string baseUrl, string relativePath)
    {
        var baseUri = new Uri(baseUrl.Trim(), UriKind.Absolute);
        string absolutePath = baseUri.AbsolutePath.TrimEnd('/');

        string effectiveBase;
        if (string.IsNullOrEmpty(absolutePath))
        {
            effectiveBase = $"{baseUri.GetLeftPart(UriPartial.Authority)}/v1/";
        }
        else if (baseUri.IsLoopback && absolutePath.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
        {
            // Local LM Studio users sometimes paste /api/v1; normalize loopback OpenAI calls to /v1/.
            string prefix = absolutePath[..^"/api/v1".Length];
            effectiveBase = $"{baseUri.GetLeftPart(UriPartial.Authority)}{prefix}/v1/";
        }
        else
        {
            effectiveBase = $"{baseUri.GetLeftPart(UriPartial.Authority)}{absolutePath}/";
        }

        return new Uri(new Uri(effectiveBase, UriKind.Absolute), relativePath.TrimStart('/'));
    }

    /// <summary>
    /// Builds an LM Studio native REST API endpoint URI (/api/v1/*) by stripping any trailing /v1 or /api/v1 suffix.
    /// </summary>
    internal static Uri BuildLmStudioNativeEndpointUri(string baseUrl, string relativeApiPath)
    {
        var baseUri = new Uri(baseUrl.Trim(), UriKind.Absolute);
        string absolutePath = baseUri.AbsolutePath.TrimEnd('/');

        if (absolutePath.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase))
        {
            absolutePath = absolutePath[..^"/api/v1".Length];
        }
        else if (absolutePath.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            absolutePath = absolutePath[..^"/v1".Length];
        }

        string serverRoot = $"{baseUri.GetLeftPart(UriPartial.Authority)}{absolutePath.TrimEnd('/')}/";
        return new Uri(new Uri(serverRoot, UriKind.Absolute), relativeApiPath.TrimStart('/'));
    }

    internal static bool TryParseNativeModelList(string json, out IReadOnlyList<LocalAiModelInfo> models)
    {
        models = Array.Empty<LocalAiModelInfo>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("models", out JsonElement modelsArray) ||
                modelsArray.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var parsed = new List<LocalAiModelInfo>();

            foreach (JsonElement item in modelsArray.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                // Skip embedding-only models when listing chat/vision models if a type discriminator is present.
                if (item.TryGetProperty("type", out JsonElement typeProp) &&
                    typeProp.ValueKind == JsonValueKind.String &&
                    string.Equals(typeProp.GetString(), "embedding", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? modelKey = ReadStringProperty(item, "key") ?? ReadStringProperty(item, "id");
                if (string.IsNullOrWhiteSpace(modelKey))
                {
                    continue;
                }

                var instanceIds = new List<string>();
                if (item.TryGetProperty("loaded_instances", out JsonElement instancesArray) &&
                    instancesArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement inst in instancesArray.EnumerateArray())
                    {
                        string? instanceId = inst.ValueKind switch
                        {
                            JsonValueKind.String => inst.GetString()?.Trim(),
                            JsonValueKind.Object => ReadStringProperty(inst, "instance_id") ?? ReadStringProperty(inst, "id"),
                            _ => null
                        };

                        if (!string.IsNullOrWhiteSpace(instanceId) &&
                            !instanceIds.Contains(instanceId, StringComparer.OrdinalIgnoreCase))
                        {
                            instanceIds.Add(instanceId);
                        }
                    }
                }

                if (!parsed.Any(existing => string.Equals(existing.Id, modelKey, StringComparison.OrdinalIgnoreCase)))
                {
                    parsed.Add(new LocalAiModelInfo(
                        Id: modelKey,
                        IsLoaded: instanceIds.Count > 0,
                        LoadedInstanceIds: instanceIds));
                }
            }

            models = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? TryExtractLoadedInstanceId(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return ReadStringProperty(doc.RootElement, "instance_id") ??
                   ReadStringProperty(doc.RootElement, "id");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static LocalAiModelInfo? FindMatchingModel(IReadOnlyList<LocalAiModelInfo> models, string requestedId)
    {
        LocalAiModelInfo? exact = models.FirstOrDefault(
            m => string.Equals(m.Id, requestedId, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        return models.FirstOrDefault(m =>
            m.LoadedInstanceIds.Any(inst => string.Equals(inst, requestedId, StringComparison.OrdinalIgnoreCase)));
    }

    private static string? ReadStringProperty(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            string? value = prop.GetString()?.Trim();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        return null;
    }

    private static void ApplyOptionalBearerToken(HttpRequestMessage request, string? token)
    {
        // Only send Authorization when a token is configured so unauthenticated local servers work seamlessly.
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        }
    }

    private static void ApplyProviderHeaders(HttpRequestMessage request, Uri endpoint)
    {
        // OpenRouter recommends identifying the desktop client via X-OpenRouter-Title.
        if (endpoint.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase) ||
            endpoint.Host.EndsWith(".openrouter.ai", StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.TryAddWithoutValidation("X-OpenRouter-Title", "Rollkomat");
        }
    }

    internal static bool TryParseRemoteCatalogModels(string json, out IReadOnlyList<RemoteCatalogModelInfo> models)
    {
        var list = new List<RemoteCatalogModelInfo>();
        models = list;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("data", out JsonElement dataArray) ||
                dataArray.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in dataArray.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? id = ReadStringProperty(item, "id");
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                {
                    continue;
                }

                string displayName = ReadStringProperty(item, "name") ?? id;
                bool supportsVision = DetectVisionCapability(item);
                list.Add(new RemoteCatalogModelInfo(id, displayName, supportsVision));
            }

            list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool DetectVisionCapability(JsonElement item)
    {
        if (!item.TryGetProperty("architecture", out JsonElement arch) || arch.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (arch.TryGetProperty("input_modalities", out JsonElement modalities) &&
            modalities.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement mod in modalities.EnumerateArray())
            {
                if (mod.ValueKind == JsonValueKind.String &&
                    string.Equals(mod.GetString()?.Trim(), "image", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        string? modalityStr = ReadStringProperty(arch, "modality");
        if (!string.IsNullOrWhiteSpace(modalityStr))
        {
            int arrowIndex = modalityStr.IndexOf("->", StringComparison.Ordinal);
            string inputSide = arrowIndex >= 0 ? modalityStr[..arrowIndex] : modalityStr;
            if (inputSide.Contains("image", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseOpenAiModelList(string json, out IReadOnlyList<string> models)
    {
        var list = new List<string>();
        models = list;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("data", out JsonElement dataArray) ||
                dataArray.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (JsonElement item in dataArray.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("id", out JsonElement idProp) &&
                    idProp.ValueKind == JsonValueKind.String)
                {
                    string? id = idProp.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(id) && !list.Contains(id, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(id);
                    }
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static LocalAiTextCompletion ExtractAssistantCompletion(string responseBody, double elapsedSeconds)
    {
        using JsonDocument doc = JsonDocument.Parse(responseBody);
        AiRequestTelemetry telemetry = ExtractUsageTelemetry(doc.RootElement, elapsedSeconds);

        if (!doc.RootElement.TryGetProperty("choices", out JsonElement choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("AI response did not contain any choices.");
        }

        JsonElement firstChoice = choices[0];
        string? finishReason = ReadStringProperty(firstChoice, "finish_reason");

        if (!firstChoice.TryGetProperty("message", out JsonElement message) ||
            !message.TryGetProperty("content", out JsonElement content))
        {
            throw new InvalidOperationException("AI response choice is missing 'message.content'.");
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return new LocalAiTextCompletion(content.GetString() ?? string.Empty, finishReason, telemetry);
        }

        // Some OpenAI-compatible servers return structured content arrays of text parts.
        if (content.ValueKind == JsonValueKind.Array)
        {
            var builder = new StringBuilder();
            foreach (JsonElement part in content.EnumerateArray())
            {
                if (part.TryGetProperty("text", out JsonElement textProp) && textProp.ValueKind == JsonValueKind.String)
                {
                    builder.AppendLine(textProp.GetString());
                }
            }

            return new LocalAiTextCompletion(builder.ToString().Trim(), finishReason, telemetry);
        }

        throw new InvalidOperationException("AI response 'message.content' has an unsupported format.");
    }

    private static AiRequestTelemetry ExtractUsageTelemetry(JsonElement root, double elapsedSeconds)
    {
        double safeElapsed = double.IsFinite(elapsedSeconds) && elapsedSeconds >= 0.0 ? elapsedSeconds : 0.0;
        if (!root.TryGetProperty("usage", out JsonElement usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return new AiRequestTelemetry(safeElapsed, null, null, null, null);
        }

        int? promptTokens = ReadIntProperty(usage, "prompt_tokens") ?? ReadIntProperty(usage, "input_tokens");
        int? completionTokens = ReadIntProperty(usage, "completion_tokens") ?? ReadIntProperty(usage, "output_tokens");
        int? totalTokens = ReadIntProperty(usage, "total_tokens");

        int? reasoningTokens = ReadIntProperty(usage, "reasoning_tokens") ?? ReadIntProperty(usage, "thoughts_token_count");
        if (!reasoningTokens.HasValue &&
            usage.TryGetProperty("completion_tokens_details", out JsonElement details) &&
            details.ValueKind == JsonValueKind.Object)
        {
            reasoningTokens = ReadIntProperty(details, "reasoning_tokens");
        }

        if (!totalTokens.HasValue && (promptTokens.HasValue || completionTokens.HasValue))
        {
            totalTokens = (promptTokens ?? 0) + (completionTokens ?? 0);
        }

        return new AiRequestTelemetry(safeElapsed, promptTokens, completionTokens, totalTokens, reasoningTokens);
    }

    private static int? ReadIntProperty(JsonElement obj, string propertyName)
    {
        if (obj.TryGetProperty(propertyName, out JsonElement prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out int value) &&
            value >= 0)
        {
            return value;
        }

        return null;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "...";
    }

    private sealed record NativeModelsQueryResult(
        bool IsSupported,
        bool IsSuccess,
        bool IsAuthenticationFailure,
        int? StatusCode,
        IReadOnlyList<LocalAiModelInfo> Models,
        string ErrorDetail);

    private sealed class ChatCompletionHttpException : InvalidOperationException
    {
        public ChatCompletionHttpException(HttpStatusCode statusCode, string responseBody, string message)
            : base(message)
        {
            StatusCode = statusCode;
            ResponseBody = responseBody ?? string.Empty;
        }

        public HttpStatusCode StatusCode { get; }

        public string ResponseBody { get; }
    }
}
