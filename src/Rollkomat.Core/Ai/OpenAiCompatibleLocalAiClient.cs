using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Rollkomat.Core.Configuration;

namespace Rollkomat.Core.Ai;

/// <summary>
/// OpenAI-compatible HTTP client for LM Studio and compatible local inference servers.
/// Attaches an Authorization: Bearer header per request only when an API token is configured.
/// </summary>
public sealed class OpenAiCompatibleLocalAiClient : ILocalAiClient
{
    private readonly HttpClient _httpClient;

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

        Uri endpoint = BuildEndpointUri(settings.BaseUrl, "models");
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        ApplyOptionalBearerToken(request, settings.ApiBearerToken);

        try
        {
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

            IReadOnlyList<string> models = ParseModelList(body);
            string message = models.Count > 0
                ? $"Connected successfully. Found {models.Count} model(s)."
                : "Connected successfully, but no models are currently reported by /v1/models. Load a Vision model in LM Studio.";

            return new LocalAiConnectionResult(
                IsSuccess: true,
                Models: models,
                Message: message,
                StatusCode: (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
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
    public async Task<string> AnalyzeFrameRawAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        byte[] jpegImageBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(jpegImageBytes);

        if (jpegImageBytes.Length == 0)
        {
            throw new ArgumentException("JPEG image payload cannot be empty.", nameof(jpegImageBytes));
        }

        string base64Image = Convert.ToBase64String(jpegImageBytes);
        string dataUrl = $"data:image/jpeg;base64,{base64Image}";

        object payload = new
        {
            model = settings.ModelId.Trim(),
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

        return await SendChatCompletionAsync(settings, payload, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string> CompleteTextRawAsync(
        LocalAiUserSettings settings,
        string systemPrompt,
        string userMessage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);

        object payload = new
        {
            model = settings.ModelId.Trim(),
            temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userMessage }
            }
        };

        return await SendChatCompletionAsync(settings, payload, cancellationToken);
    }

    private async Task<string> SendChatCompletionAsync(
        LocalAiUserSettings settings,
        object payload,
        CancellationToken cancellationToken)
    {
        Uri endpoint = BuildEndpointUri(settings.BaseUrl, "chat/completions");
        string jsonPayload = JsonSerializer.Serialize(payload);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };

        ApplyOptionalBearerToken(request, settings.ApiBearerToken);

        using HttpResponseMessage response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new LocalAiAuthenticationException(
                $"Local AI server rejected authentication ({(int)response.StatusCode}). Verify your LM Studio API Bearer Token in Settings.",
                (int)response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Local AI server returned HTTP {(int)response.StatusCode}: {Truncate(responseBody, 300)}");
        }

        return ExtractAssistantContent(responseBody);
    }

    internal static Uri BuildEndpointUri(string baseUrl, string relativePath)
    {
        string normalizedBase = baseUrl.Trim().TrimEnd('/') + "/";
        return new Uri(new Uri(normalizedBase, UriKind.Absolute), relativePath.TrimStart('/'));
    }

    private static void ApplyOptionalBearerToken(HttpRequestMessage request, string? token)
    {
        // Only send Authorization when a token is configured so unauthenticated local servers work seamlessly.
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        }
    }

    private static IReadOnlyList<string> ParseModelList(string json)
    {
        var models = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return models;
        }

        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out JsonElement dataArray) ||
            dataArray.ValueKind != JsonValueKind.Array)
        {
            return models;
        }

        foreach (JsonElement item in dataArray.EnumerateArray())
        {
            if (item.TryGetProperty("id", out JsonElement idProp) && idProp.ValueKind == JsonValueKind.String)
            {
                string? id = idProp.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(id) && !models.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    models.Add(id);
                }
            }
        }

        return models;
    }

    private static string ExtractAssistantContent(string responseBody)
    {
        using JsonDocument doc = JsonDocument.Parse(responseBody);
        if (!doc.RootElement.TryGetProperty("choices", out JsonElement choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("Local AI response did not contain any choices.");
        }

        JsonElement firstChoice = choices[0];
        if (!firstChoice.TryGetProperty("message", out JsonElement message) ||
            !message.TryGetProperty("content", out JsonElement content))
        {
            throw new InvalidOperationException("Local AI response choice is missing 'message.content'.");
        }

        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? string.Empty;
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

            return builder.ToString().Trim();
        }

        throw new InvalidOperationException("Local AI response 'message.content' has an unsupported format.");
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
}
