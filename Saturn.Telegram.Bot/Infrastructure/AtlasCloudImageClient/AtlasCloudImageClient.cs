using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Saturn.Bot.Service.Services.Prompts;

namespace Saturn.Bot.Service.Infrastructure.AtlasCloudImageClient;

public class AtlasCloudImageClient
{
    private const string TextToImageModel = "openai/gpt-image-2.6-flare/text-to-image";
    private const string TextToImageFallbackModel = "bytedance/seedream-v5.0-flash/text-to-image";
    private const string EditModel = "openai/gpt-image-2.6-flare/edit";
    private const string EditFallbackModel = "bytedance/seedream-v5.0-flash/edit";
    private const string ImageToVideoModel = "xai/grok-imagine-video-v1.5-lite-developer/image-to-video";
    private const string ImageToVideoFallbackModel = "bytedance/seedance-2.0-fast/image-to-video";

    private static readonly TimeSpan ImageTimeout = TimeSpan.FromMinutes(3);

    private readonly HttpClient _httpClient;
    private readonly ILogger<AtlasCloudImageClient> _logger;
    private readonly ILogger _costLogger;

    public AtlasCloudImageClient(HttpClient httpClient, ILogger<AtlasCloudImageClient> logger, ILoggerFactory loggerFactory)
    {
        _httpClient = httpClient;
        _logger = logger;
        _costLogger = loggerFactory.CreateLogger(AtlasCloudCostLog.Category);
    }

    public Task<byte[]> GenerateImageAsync(string prompt, Action<string>? onStatusChanged = null) =>
        ExecuteImageWithFallbackAsync(
            prompt,
            0,
            TextToImageModel,
            new
            {
                model = TextToImageModel,
                prompt
            },
            TextToImageFallbackModel,
            new
            {
                model = TextToImageFallbackModel,
                prompt,
                enable_base64_output = true
            },
            onStatusChanged);

    public Task<byte[]> EditImageAsync(IReadOnlyList<byte[]> imageBytesList, string prompt, Action<string>? onStatusChanged = null)
    {
        var images = imageBytesList.Select(b => $"data:image/jpeg;base64,{Convert.ToBase64String(b)}").ToArray();

        return ExecuteImageWithFallbackAsync(
            prompt,
            images.Length,
            EditModel,
            new
            {
                model = EditModel,
                prompt,
                images,
                size = "auto"
            },
            EditFallbackModel,
            new
            {
                model = EditFallbackModel,
                prompt,
                images,
                enable_base64_output = true
            },
            onStatusChanged);
    }

    public async Task<byte[]> GenerateVideoFromImageAsync(byte[] imageBytes, string? prompt, string aspectRatio, bool generateAudio = false, Action<string>? onStatusChanged = null, CancellationToken cancellationToken = default)
    {
        var effectivePrompt = string.IsNullOrWhiteSpace(prompt)
            ? PromptLibrary.Get("Media/AnimateImage")
            : prompt;

        var image = $"data:image/jpeg;base64,{Convert.ToBase64String(imageBytes)}";

        var primaryRequest = new
        {
            model = ImageToVideoModel,
            prompt = effectivePrompt,
            image,
            resolution = "720p",
            duration = 5,
            aspect_ratio = "auto"
        };

        var fallbackRequest = new
        {
            model = ImageToVideoFallbackModel,
            prompt = effectivePrompt,
            image,
            resolution = "720p",
            duration = 5,
            ratio = aspectRatio,
            generate_audio = generateAudio,
            watermark = false
        };

        try
        {
            return await ExecuteVideoAsync(ImageToVideoModel, effectivePrompt, aspectRatio, generateAudio, primaryRequest, onStatusChanged, cancellationToken);
        }
        catch (Exception ex) when (IsModerationRejection(ex))
        {
            _logger.LogWarning(
                "AtlasCloud model {Model} rejected request ({Reason}), falling back to {FallbackModel}",
                ImageToVideoModel, ex.Message, ImageToVideoFallbackModel);

            return await ExecuteVideoAsync(ImageToVideoFallbackModel, effectivePrompt, aspectRatio, generateAudio, fallbackRequest, onStatusChanged, cancellationToken);
        }
    }

    private async Task<byte[]> ExecuteVideoAsync(
        string model,
        string prompt,
        string aspectRatio,
        bool generateAudio,
        object request,
        Action<string>? onStatusChanged,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation(
            "AtlasCloud video request: model {Model}, ratio {AspectRatio}, audio {GenerateAudio}, prompt: {Prompt}",
            model, aspectRatio, generateAudio, prompt);

        var response = await _httpClient.PostAsJsonAsync("api/v1/model/generateVideo", request, cancellationToken);
        response.EnsureSuccessStatusCode();

        using var startJson = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
        var predictionId = startJson!.RootElement
            .GetProperty("data")
            .GetProperty("id")
            .GetString()
            ?? throw new InvalidOperationException("Не получен prediction ID от AtlasCloud video API");

        _logger.LogInformation("AtlasCloud video prediction {PredictionId} started (model {Model})", predictionId, model);

        return await PollVideoResultAsync(predictionId, model, onStatusChanged, cancellationToken);
    }

    private async Task<byte[]> ExecuteImageWithFallbackAsync(
        string prompt,
        int imageCount,
        string primaryModel,
        object primaryRequest,
        string fallbackModel,
        object fallbackRequest,
        Action<string>? onStatusChanged)
    {
        try
        {
            return await ExecuteImageAsync(primaryModel, prompt, imageCount, primaryRequest, onStatusChanged);
        }
        catch (Exception ex) when (IsModerationRejection(ex))
        {
            _logger.LogWarning(
                "AtlasCloud model {Model} rejected request ({Reason}), falling back to {FallbackModel}",
                primaryModel, ex.Message, fallbackModel);

            return await ExecuteImageAsync(fallbackModel, prompt, imageCount, fallbackRequest, onStatusChanged);
        }
    }

    private static bool IsModerationRejection(Exception ex) =>
        ex switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.BadRequest } => true,
            AtlasCloudPredictionFailedException { Status: "failed" } => true,
            _ => false
        };

    private async Task<byte[]> ExecuteImageAsync(string model, string prompt, int imageCount, object request, Action<string>? onStatusChanged)
    {
        _logger.LogInformation(
            "AtlasCloud image request: model {Model}, input images {ImageCount}, prompt: {Prompt}",
            model, imageCount, prompt);

        var response = await _httpClient.PostAsJsonAsync("api/v1/model/generateImage", request);
        response.EnsureSuccessStatusCode();

        using var startJson = await response.Content.ReadFromJsonAsync<JsonDocument>();
        var predictionId = startJson!.RootElement
            .GetProperty("data")
            .GetProperty("id")
            .GetString()
            ?? throw new InvalidOperationException("Не получен prediction ID от AtlasCloud");

        _logger.LogInformation("AtlasCloud image prediction {PredictionId} started (model {Model})", predictionId, model);

        return await PollImageResultAsync(predictionId, model, onStatusChanged);
    }

    private async Task<byte[]> PollImageResultAsync(string predictionId, string model, Action<string>? onStatusChanged)
    {
        var deadline = DateTime.UtcNow + ImageTimeout;

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));

            var resultResponse = await _httpClient.GetAsync($"api/v1/model/result/{predictionId}");
            resultResponse.EnsureSuccessStatusCode();

            using var resultJson = await resultResponse.Content.ReadFromJsonAsync<JsonDocument>();
            var data = resultJson!.RootElement.GetProperty("data");
            var status = data.GetProperty("status").GetString();

            if (status != null)
            {
                onStatusChanged?.Invoke(status);
            }

            if (status is "completed" or "succeeded")
            {
                LogCost(data, predictionId, model);
                var output = GetFirstOutput(data, predictionId, "изображения");
                return await ReadImageOutputAsync(output);
            }

            ThrowIfTerminalFailure(data, status, "изображения");
        }

        throw new TimeoutException($"AtlasCloud не вернул изображение за {ImageTimeout.TotalMinutes} мин (prediction {predictionId})");
    }

    private static string GetFirstOutput(JsonElement data, string predictionId, string subject)
    {
        var output = data.TryGetProperty("outputs", out var outputs)
                     && outputs.ValueKind == JsonValueKind.Array
                     && outputs.GetArrayLength() > 0
            ? outputs[0].GetString()
            : null;

        if (string.IsNullOrEmpty(output))
        {
            throw new AtlasCloudPredictionFailedException("failed", "empty outputs", $"AtlasCloud вернул пустой результат для {subject} (prediction {predictionId})");
        }

        return output;
    }

    private async Task<byte[]> ReadImageOutputAsync(string output)
    {
        if (output.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || output.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var imageResponse = await _httpClient.GetAsync(output);
            imageResponse.EnsureSuccessStatusCode();
            return await imageResponse.Content.ReadAsByteArrayAsync();
        }

        var commaIndex = output.IndexOf(',');
        var b64 = output.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && commaIndex >= 0
            ? output[(commaIndex + 1)..]
            : output;

        return Convert.FromBase64String(b64);
    }

    private async Task<byte[]> PollVideoResultAsync(string predictionId, string model, Action<string>? onStatusChanged, CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);

            var resultResponse = await _httpClient.GetAsync($"api/v1/model/result/{predictionId}", cancellationToken);
            resultResponse.EnsureSuccessStatusCode();

            using var resultJson = await resultResponse.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken);
            var data = resultJson!.RootElement.GetProperty("data");
            var status = data.GetProperty("status").GetString();

            if (status != null)
            {
                onStatusChanged?.Invoke(status);
            }

            if (status is "completed" or "succeeded")
            {
                LogCost(data, predictionId, model);
                var videoUrl = GetFirstOutput(data, predictionId, "видео");

                var videoResponse = await _httpClient.GetAsync(videoUrl, cancellationToken);
                videoResponse.EnsureSuccessStatusCode();
                return await videoResponse.Content.ReadAsByteArrayAsync(cancellationToken);
            }

            ThrowIfTerminalFailure(data, status, "видео");
        }
    }

    private void LogCost(JsonElement data, string predictionId, string model)
    {
        var price = ReadPrice(data);
        if (price == null)
        {
            _costLogger.LogWarning("{Model}: cost not reported (prediction {PredictionId})", model, predictionId);
            return;
        }

        _costLogger.LogInformation("{Model}: {Cost:F6} USD (prediction {PredictionId})", model, price.Value, predictionId);
    }

    private static decimal? ReadPrice(JsonElement data)
    {
        if (!data.TryGetProperty("price", out var price))
        {
            return null;
        }

        return price.ValueKind switch
        {
            JsonValueKind.Number when price.TryGetDecimal(out var value) => value,
            JsonValueKind.String when decimal.TryParse(price.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) => value,
            _ => null
        };
    }

    private static void ThrowIfTerminalFailure(JsonElement data, string? status, string subject)
    {
        if (status is not ("failed" or "timeout" or "canceled"))
        {
            return;
        }

        var error = data.TryGetProperty("error", out var errorElement) && errorElement.ValueKind == JsonValueKind.String
            ? errorElement.GetString()
            : null;

        throw new AtlasCloudPredictionFailedException(status, error, $"AtlasCloud вернул статус {status} для {subject}: {error}");
    }
}
