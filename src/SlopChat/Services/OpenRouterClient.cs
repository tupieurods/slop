using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SlopChat.Models;

namespace SlopChat.Services
{
  public class OpenRouterClient
  {
    private readonly HttpClient _httpClient;
    private readonly ILogger<OpenRouterClient> _logger;
    private readonly ConcurrentDictionary<string, ImageModelInfo> _imageModelCache = new();

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
      PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StreamTotalTimeout = TimeSpan.FromMinutes(10);

    private const string FallbackToolIcon = "🔧";
    private const string ReasoningFallbackIcon = "💭";
    private const int MaxStreamingAttempts = 3;

    private static readonly IReadOnlyDictionary<string, string> ToolIcons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["get_current_date"] = "📅",
      ["web_search"] = "🌐",
      ["image_search"] = "🖼️",
      ["fetch_url"] = "🕷",
      ["render_chart"] = "📊",
      ["render_diagram"] = "🔀",
      ["render_world_map"] = "🗺️"
    };

    private static readonly string[] PrefixIcons = [..ToolIcons.Values.Append(FallbackToolIcon).Append(ReasoningFallbackIcon).Distinct().OrderByDescending(icon => icon.Length)];

    public OpenRouterClient(HttpClient httpClient, string apiKey, ILogger<OpenRouterClient> logger)
    {
      _httpClient = httpClient;
      _httpClient.BaseAddress = new Uri("https://openrouter.ai/api/v1/");
      _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
      _logger = logger;
    }

    public virtual async Task<string> GetCompletionAsync(
      List<ChatMessage> messages,
      string model,
      CancellationToken ct,
      IToolExecutor? toolExecutor = null
    ) => (await GetCompletionWithMediaAsync(messages, model, ct, toolExecutor)).Text;

    public virtual async Task<CompletionResult> GetCompletionWithMediaAsync(
      List<ChatMessage> messages,
      string model,
      CancellationToken ct,
      IToolExecutor? toolExecutor = null
    )
    {
      List<byte[]> images = [];
      try
      {
        List<ToolDefinition>? tools = null;
        if(toolExecutor is not null)
        {
          var defs = await toolExecutor.GetToolDefinitionsAsync(ct);
          if(defs.Count > 0)
          {
            tools = [..defs];
            _logger.LogInformation("Including {Count} tools in request", tools.Count);
          }
          else
          {
            _logger.LogWarning("Tool executor returned 0 tool definitions");
          }
        }

        var workingMessages = new List<ChatMessage>(messages);
        const int maxIterations = 8;
        var executedToolNames = new List<string>();
        bool resampled = false;

        for(int i = 0; i < maxIterations; i++)
        {
          var request = new ChatCompletionRequest
          {
            Model = model,
            Messages = workingMessages,
            Tools = tools,
            Reasoning = new ReasoningOptions { Enabled = true }
          };

          ChatCompletionResponse response = await SendStreamingCompletionRequestAsync(request, ct);
          ChatChoice choice = response.Choices.FirstOrDefault()
                              ?? throw new InvalidOperationException("OpenRouter returned no choices");

          _logger.LogDebug("Finish reason: {FinishReason}, has tool calls: {HasToolCalls}",
            choice.FinishReason, choice.Message?.ToolCalls is not null);

          bool isToolCallFinish = choice.FinishReason == "tool_calls";
          bool hasToolCallsInMessage = choice.Message?.ToolCalls is { Count: > 0 };

          if(isToolCallFinish && hasToolCallsInMessage && toolExecutor is not null)
          {
            workingMessages.Add(ChatMessage.Assistant(choice.Message!.ToolCalls!, choice.Message.ReasoningDetails));
            foreach(Models.ToolCall toolCall in choice.Message!.ToolCalls!)
            {
              _logger.LogInformation("Executing tool {ToolName}", toolCall.Function.Name);
              ToolExecutionResult result = await toolExecutor.ExecuteAsync(toolCall.Function.Name, toolCall.Function.Arguments, ct);
              images.AddRange(result.Images);
              workingMessages.Add(ChatMessage.Tool(toolCall.Id, result.Text));
              executedToolNames.Add(toolCall.Function.Name);
            }
            continue;
          }

          if(isToolCallFinish && !hasToolCallsInMessage)
          {
            _logger.LogWarning(
              "Empty model response recovery: finish_reason=tool_calls but ToolCalls is null/empty, model={Model}, finishReason={FinishReason}, nativeFinishReason={NativeFinishReason}; routing to force-final",
              model, choice.FinishReason, choice.NativeFinishReason);
            break;
          }

          string? content = choice.Message?.Content;
          if(!LlmOutputSanitizer.IsBlank(content))
          {
            return new CompletionResult(ResolveFinalText(choice.Message, executedToolNames), images);
          }

          if(!string.IsNullOrEmpty(content))
          {
            _logger.LogWarning(
              "Blank/degenerate model output discarded, model={Model}, rawLength={RawLength}, resampling={Resampling}",
              model,
              content.Length,
              !resampled
            );
            if(!resampled)
            {
              resampled = true;
              // The resample does not consume a tool iteration.
              i--;
              continue;
            }
          }

          if(!string.IsNullOrEmpty(choice.Message?.Reasoning))
          {
            string? summarized = await TrySummarizeReasoningAsync(workingMessages, choice.Message!.Reasoning!, model, executedToolNames, ct);
            if(summarized is not null)
            {
              return new CompletionResult(summarized, images);
            }
            _logger.LogWarning(
              "Empty model response recovery: in-loop content empty, model={Model}, finishReason={FinishReason}, nativeFinishReason={NativeFinishReason}; using level-{Level}",
              model, choice.FinishReason, choice.NativeFinishReason, "4 (reasoning)");
          }
          else
          {
            _logger.LogWarning(
              "Empty model response recovery: in-loop content empty, model={Model}, finishReason={FinishReason}, nativeFinishReason={NativeFinishReason}; using level-{Level}",
              model, choice.FinishReason, choice.NativeFinishReason, "5 (placeholder)");
          }

          return new CompletionResult(ResolveFinalText(choice.Message, executedToolNames), images);
        }

        _logger.LogWarning("Reached max tool call iterations ({Max}), forcing final response", maxIterations);

        const string nudge = "You have used the tool budget. Based ONLY on the tool results above, give the user a final plain-text answer now. Do not call any more tools.";

        var level2Messages = new List<ChatMessage>(workingMessages) { ChatMessage.User(nudge) };
        var level2Request = new ChatCompletionRequest
        {
          Model = model,
          Messages = level2Messages,
          Tools = tools,
          ToolChoice = "none",
          Reasoning = new ReasoningOptions { Enabled = true }
        };
        ChatCompletionResponse level2Response = await SendStreamingCompletionRequestAsync(level2Request, ct);
        ChatChoice level2Choice = level2Response.Choices.FirstOrDefault()
                                  ?? throw new InvalidOperationException("OpenRouter returned no choices in level-2 retry");
        ChatChoiceMessage? level2Message = level2Choice.Message;

        if(!LlmOutputSanitizer.IsBlank(level2Message?.Content))
        {
          _logger.LogWarning(
            "Empty model response recovery: level-2 (force-final, tool_choice=none) produced text, model={Model}, finishReason={FinishReason}, nativeFinishReason={NativeFinishReason}",
            model, level2Choice.FinishReason, level2Choice.NativeFinishReason);
          return new CompletionResult(ResolveFinalText(level2Message, executedToolNames), images);
        }

        string level45 = !string.IsNullOrEmpty(level2Message?.Reasoning) ? "4 (reasoning)" : "5 (placeholder)";
        _logger.LogWarning(
          "Empty model response recovery: level-2 returned empty content, model={Model}, finishReason={FinishReason}, nativeFinishReason={NativeFinishReason}; using level-{Level}",
          model, level2Choice.FinishReason, level2Choice.NativeFinishReason, level45);

        return new CompletionResult(ResolveFinalText(level2Message, executedToolNames), images);
      }
      catch(Exception ex)
      {
        _logger.LogError(ex, "OpenRouter API error");
        return new CompletionResult($"OpenRouter API error: {ex.Message}", images);
      }
    }

    public async Task<List<string>> GetModelsAsync(CancellationToken ct)
    {
      try
      {
        using HttpResponseMessage response = await _httpClient.GetAsync("models", ct);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(ct);
        ModelListResponse? modelList = JsonSerializer.Deserialize<ModelListResponse>(json, JsonOptions);

        return modelList?.Data.Select(m => m.Id).ToList() ?? [];
      }
      catch(Exception ex)
      {
        _logger.LogError(ex, "Failed to fetch models from OpenRouter");
        return [];
      }
    }


    public async Task<List<ImageModelInfo>> GetImageModelsAsync(CancellationToken ct)
    {
      try
      {
        using HttpResponseMessage response = await _httpClient.GetAsync("models?output_modalities=image", ct);
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(ct);
        ModelListResponse? modelList = JsonSerializer.Deserialize<ModelListResponse>(json, JsonOptions);

        var models = modelList?.Data
          .Select(m => new ImageModelInfo
          {
            Id = m.Id,
            CanOutputText = m.Architecture?.OutputModalities?.Contains("text", StringComparer.OrdinalIgnoreCase) == true
          })
          .ToList() ?? [];

        foreach(var model in models)
        {
          _imageModelCache[model.Id] = model;
        }

        return models;
      }
      catch(Exception ex)
      {
        _logger.LogError(ex, "Failed to fetch image models from OpenRouter");
        return [];
      }
    }

    public async Task<ImageGenerationResult> GenerateImageAsync(string prompt, string model, CancellationToken ct)
    {
      try
      {
        ImageModelInfo? info = await ResolveImageModelAsync(model, ct);
        if(info is { CanOutputText: false })
        {
          return await GenerateViaImagesApiAsync(prompt, model, null, null, ct);
        }

        var request = new ChatCompletionRequest
        {
          Model = model,
          Messages =
          [
            ChatMessage.System(
              "You are an image generation assistant. Generate an image based on the user's prompt. Do not ask clarifying questions — just create the image."
            ),
            ChatMessage.User(prompt)
          ],
          Modalities = ["image", "text"],
          Usage = new UsageOptions { Include = true }
        };

        ChatCompletionResponse response = await SendCompletionRequestAsync(request, ct);
        return ExtractImageFromResponse(response);
      }
      catch(Exception ex)
      {
        _logger.LogError(ex, "Image generation error");
        return ImageGenerationResult.Failure($"Image generation error: {ex.Message}");
      }
    }

    public async Task<ImageGenerationResult> GenerateImageFromImageAsync(
      string prompt,
      string model,
      string imageDataUrl,
      string? aspectRatio,
      CancellationToken ct
    )
    {
      try
      {
        ImageModelInfo? info = await ResolveImageModelAsync(model, ct);
        if(info is { CanOutputText: false })
        {
          return await WithAspectRatioFallbackAsync(
            aspectRatio,
            model,
            ratio => GenerateViaImagesApiAsync(prompt, model, imageDataUrl, ratio, ct)
          );
        }

        var userMessage = ChatMessage.UserMultimodal(
        [
          ContentPart.TextContent(prompt),
          ContentPart.Image(imageDataUrl)
        ]);

        var request = new ChatCompletionRequest
        {
          Model = model,
          Messages =
          [
            ChatMessage.System(
              "You are an image generation assistant. Generate an image based on the user's prompt and the provided reference image. Do not ask clarifying questions — just create the image."
            ),
            userMessage
          ],
          Modalities = ["image", "text"],
          Usage = new UsageOptions { Include = true }
        };

        ChatCompletionResponse response = await WithAspectRatioFallbackAsync(
          aspectRatio,
          model,
          ratio =>
          {
            request.ImageConfig = ratio is null ? null : new ImageConfig { AspectRatio = ratio };
            return SendCompletionRequestAsync(request, ct);
          }
        );
        return ExtractImageFromResponse(response);
      }
      catch(Exception ex)
      {
        _logger.LogError(ex, "Image-to-image generation error");
        return ImageGenerationResult.Failure($"Image-to-image generation error: {ex.Message}");
      }
    }

    private async Task<ImageModelInfo?> ResolveImageModelAsync(string model, CancellationToken ct)
    {
      if(_imageModelCache.TryGetValue(model, out ImageModelInfo? cached))
      {
        return cached;
      }

      List<ImageModelInfo> models = await GetImageModelsAsync(ct);
      return models.FirstOrDefault(m => m.Id == model);
    }

    private async Task<T> WithAspectRatioFallbackAsync<T>(string? aspectRatio, string model, Func<string?, Task<T>> send)
    {
      if(aspectRatio is null)
      {
        return await send(null);
      }

      try
      {
        return await send(aspectRatio);
      }
      catch(HttpRequestException ex) when(ex.StatusCode == HttpStatusCode.BadRequest)
      {
        _logger.LogWarning(
          ex,
          "Image request with aspect_ratio={AspectRatio} rejected with 400 for model={Model}; retrying without aspect ratio",
          aspectRatio,
          model
        );
        return await send(null);
      }
    }

    private async Task<ImageGenerationResult> GenerateViaImagesApiAsync(
      string prompt,
      string model,
      string? imageDataUrl,
      string? aspectRatio,
      CancellationToken ct
    )
    {
      var request = new ImagesApiRequest
      {
        Model = model,
        Prompt = prompt,
        InputReferences = imageDataUrl is null ? null : [ContentPart.Image(imageDataUrl)],
        AspectRatio = aspectRatio
      };

      string json = JsonSerializer.Serialize(request, JsonOptions);
      _logger.LogDebug(
        "OpenRouter images request: model={Model}, references={ReferenceCount}, aspect_ratio={AspectRatio}",
        model,
        request.InputReferences?.Count ?? 0,
        aspectRatio
      );

      using var content = new StringContent(json, Encoding.UTF8, "application/json");

      using HttpResponseMessage response = await _httpClient.PostAsync("images", content, ct);
      string responseJson = await response.Content.ReadAsStringAsync(ct);

      if(!response.IsSuccessStatusCode)
      {
        throw new HttpRequestException($"OpenRouter API returned {(int)response.StatusCode}: {responseJson}", null, response.StatusCode);
      }

      ImagesApiResponse imagesResponse = JsonSerializer.Deserialize<ImagesApiResponse>(responseJson, JsonOptions)
                                         ?? throw new InvalidOperationException("Failed to deserialize OpenRouter images response");
      _logger.LogDebug(
        "OpenRouter images response: images={ImageCount}, cost={Cost}",
        imagesResponse.Data.Count,
        imagesResponse.Usage?.Cost
      );

      return ExtractImageFromImagesResponse(imagesResponse);
    }

    private ImageGenerationResult ExtractImageFromImagesResponse(ImagesApiResponse response)
    {
      string? base64 = response.Data.FirstOrDefault()?.B64Json;
      if(string.IsNullOrEmpty(base64))
      {
        _logger.LogWarning("Images API response contained no image data");
        return ImageGenerationResult.Failure("Model returned empty response.");
      }

      try
      {
        byte[] bytes = Convert.FromBase64String(base64);
        return ImageGenerationResult.Success(bytes, null, response.Usage?.Cost);
      }
      catch(FormatException ex)
      {
        _logger.LogWarning(ex, "Failed to decode base64 image data from Images API");
        return ImageGenerationResult.Failure("Failed to decode image data.");
      }
    }

    private ImageGenerationResult ExtractImageFromResponse(ChatCompletionResponse response)
    {
      double? cost = response.Usage?.Cost;
      ChatChoiceMessage? message = response.Choices.FirstOrDefault()?.Message;
      if(message is null)
      {
        _logger.LogWarning("Image generation response contained no message");
        return ImageGenerationResult.Failure("No response from model.");
      }

      if(message.Images is { Count: > 0 })
      {
        string? dataUrl = message.Images[0].ImageUrl?.Url;
        if(dataUrl is not null)
        {
          int base64Start = dataUrl.IndexOf("base64,", StringComparison.Ordinal);
          if(base64Start >= 0)
          {
            string base64 = dataUrl[(base64Start + "base64,".Length)..];
            try
            {
              byte[] bytes = Convert.FromBase64String(base64);
              return ImageGenerationResult.Success(bytes, message.Content, cost);
            }
            catch(FormatException ex)
            {
              _logger.LogWarning(ex, "Failed to decode base64 image data");
            }
          }
          else
          {
            _logger.LogWarning("Image URL is not a base64 data URL");
          }
        }
      }

      if(!string.IsNullOrEmpty(message.Content))
      {
        _logger.LogWarning("Image generation returned text instead of image");
        return ImageGenerationResult.TextOnly(message.Content, cost);
      }

      _logger.LogWarning("Image generation response contained no images and no text");
      return ImageGenerationResult.Failure("Model returned empty response.");
    }

    private async Task<string?> TrySummarizeReasoningAsync(
      List<ChatMessage> history,
      string reasoningText,
      string model,
      IReadOnlyList<string> executedToolNames,
      CancellationToken ct)
    {
      try
      {
        var newMessages = new List<ChatMessage>(history)
        {
          ChatMessage.System(
            "The user asked a question and the assistant produced internal reasoning but failed to deliver a final answer. Below the user will paste that raw reasoning. Produce a clear, concise final answer for the user in plain text. Do not call any tools. Do not repeat or quote the reasoning itself."),
          ChatMessage.User(
            "Here is the raw reasoning from your previous attempt. Based on it, give the user a final answer now:\n\n" + reasoningText)
        };

        var request = new ChatCompletionRequest
        {
          Model = model,
          Messages = newMessages,
          Tools = null,
          ToolChoice = "none",
          Reasoning = new ReasoningOptions { Enabled = true }
        };

        ChatCompletionResponse response = await SendStreamingCompletionRequestAsync(request, ct);
        ChatChoice? choice = response.Choices.FirstOrDefault();
        string? content = choice?.Message?.Content;

        if(!LlmOutputSanitizer.IsBlank(content))
        {
          _logger.LogInformation(
            "Empty model response recovery: summarize-reasoning produced text, model={Model}, finishReason={FinishReason}",
            model, choice!.FinishReason);
          string sanitized = LlmOutputSanitizer.Sanitize(content);
          string prefix = BuildToolIconPrefix(executedToolNames);
          return prefix.Length > 0 ? prefix + " " + sanitized : sanitized;
        }

        _logger.LogWarning(
          "Empty model response recovery: summarize-reasoning returned empty content, model={Model}, finishReason={FinishReason}",
          model, choice?.FinishReason);
        return null;
      }
      catch(Exception ex)
      {
        _logger.LogWarning(ex, "Empty model response recovery: summarize-reasoning threw an exception, model={Model}", model);
        return null;
      }
    }

    internal static string BuildToolIconPrefix(IReadOnlyList<string> executedToolNames)
    {
      if(executedToolNames.Count == 0)
      {
        return string.Empty;
      }

      var sb = new StringBuilder(executedToolNames.Count * 2);
      foreach(string name in executedToolNames)
      {
        sb.Append(ToolIcons.TryGetValue(name, out string? icon) ? icon : FallbackToolIcon);
      }
      return sb.ToString();
    }

    internal static string StripToolIconPrefix(string text)
    {
      int index = 0;
      while(TryMatchPrefixIcon(text, index, out int iconLength))
      {
        index += iconLength;
        if(index < text.Length && text[index] == ' ')
        {
          index++;
        }
      }

      return index == 0 || index == text.Length ? text : text[index..];
    }

    internal static string ResolveFinalText(ChatChoiceMessage? message, IReadOnlyList<string> executedToolNames)
    {
      string text;
      string sanitizedContent = LlmOutputSanitizer.Sanitize(message?.Content ?? string.Empty);
      if(!string.IsNullOrWhiteSpace(sanitizedContent))
      {
        text = sanitizedContent;
      }
      else if(!string.IsNullOrEmpty(message?.Reasoning))
      {
        text = ReasoningFallbackIcon + " " + LlmOutputSanitizer.Sanitize(message.Reasoning);
      }
      else
      {
        text = "(no response)";
      }

      string prefix = BuildToolIconPrefix(executedToolNames);
      return prefix.Length > 0 ? prefix + " " + text : text;
    }

    private static bool TryMatchPrefixIcon(string text, int index, out int iconLength)
    {
      foreach(string icon in PrefixIcons)
      {
        if(text.AsSpan(index).StartsWith(icon, StringComparison.Ordinal))
        {
          iconLength = icon.Length;
          return true;
        }
      }

      iconLength = 0;
      return false;
    }

    private async Task<ChatCompletionResponse> SendCompletionRequestAsync(ChatCompletionRequest request, CancellationToken ct)
    {
      string json = JsonSerializer.Serialize(request, JsonOptions);
      _logger.LogDebug("OpenRouter request: {Json}", json);

      using var content = new StringContent(json, Encoding.UTF8, "application/json");

      using HttpResponseMessage response = await _httpClient.PostAsync("chat/completions", content, ct);
      string responseJson = await response.Content.ReadAsStringAsync(ct);
      _logger.LogDebug("OpenRouter response: {Json}", responseJson.Trim());

      if(!response.IsSuccessStatusCode)
      {
        throw new HttpRequestException($"OpenRouter API returned {(int)response.StatusCode}: {responseJson}", null, response.StatusCode);
      }

      return JsonSerializer.Deserialize<ChatCompletionResponse>(responseJson, JsonOptions)
             ?? throw new InvalidOperationException("Failed to deserialize OpenRouter response");
    }

    private async Task<ChatCompletionResponse> SendStreamingCompletionRequestAsync(ChatCompletionRequest request, CancellationToken ct)
    {
      for(int attempt = 1; ; attempt++)
      {
        try
        {
          return await SendStreamingCompletionAttemptAsync(request, ct);
        }
        catch(Exception ex) when(attempt < MaxStreamingAttempts && !ct.IsCancellationRequested && IsTransportFailure(ex))
        {
          _logger.LogWarning(
            ex,
            "OpenRouter streaming request transport failure (attempt {Attempt}/{MaxAttempts}), model={Model}; retrying",
            attempt,
            MaxStreamingAttempts,
            request.Model
          );
        }
      }
    }

    // Mid-stream API errors (HttpRequestException without status, error kind or inner exception) are not transport failures.
    private static bool IsTransportFailure(Exception ex) => ex switch
    {
      IOException => true,
      HttpRequestException { StatusCode: null } hre => hre.HttpRequestError != HttpRequestError.Unknown || hre.InnerException is IOException or SocketException,
      _ => false
    };

    private async Task<ChatCompletionResponse> SendStreamingCompletionAttemptAsync(ChatCompletionRequest request, CancellationToken ct)
    {
      request.Stream = true;
      string json = JsonSerializer.Serialize(request, JsonOptions);
      _logger.LogDebug("OpenRouter streaming request: {Json}", json);

      using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
      {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
      };

      using HttpResponseMessage response = await _httpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
      if(!response.IsSuccessStatusCode)
      {
        string errorJson = await response.Content.ReadAsStringAsync(ct);
        throw new HttpRequestException($"OpenRouter API returned {(int)response.StatusCode}: {errorJson}", null, response.StatusCode);
      }

      await using Stream body = await response.Content.ReadAsStreamAsync(ct);
      ChatCompletionResponse result = await OpenRouterStreamReader.ReadAsync(body, StreamIdleTimeout, StreamTotalTimeout, ct);
      if(_logger.IsEnabled(LogLevel.Debug))
      {
        _logger.LogDebug("OpenRouter streamed response: {Json}", JsonSerializer.Serialize(result, JsonOptions));
      }

      return result;
    }
  }
}
