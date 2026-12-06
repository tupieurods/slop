using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SlopChat.Models;
using SlopChat.Services;

namespace SlopChat.Tests
{
  public class OpenRouterClientStreamingTests
  {
    private const string Model = "google/gemini-3.1-pro-preview";

    [Fact]
    public async Task GetCompletionAsync_SendsStreamTrueInRequestBody()
    {
      string? capturedBody = null;
      var client = CreateClient(request =>
      {
        capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        return SseResponse("""
          data: {"choices":[{"delta":{"content":"hi"},"finish_reason":"stop"}]}

          data: [DONE]

          """);
      });

      await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.NotNull(capturedBody);
      using JsonDocument body = JsonDocument.Parse(capturedBody);
      Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task GetCompletionAsync_SendsReasoningEnabledInRequestBody()
    {
      string? capturedBody = null;
      var client = CreateClient(request =>
      {
        capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        return SseResponse("""
          data: {"choices":[{"delta":{"content":"hi"},"finish_reason":"stop"}]}

          data: [DONE]

          """);
      });

      await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.NotNull(capturedBody);
      using JsonDocument body = JsonDocument.Parse(capturedBody);
      Assert.True(body.RootElement.GetProperty("reasoning").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task GetCompletionAsync_SseResponse_ReturnsAssembledText()
    {
      var client = CreateClient(_ => SseResponse("""
        : OPENROUTER PROCESSING

        data: {"id":"gen-1","model":"m","choices":[{"delta":{"content":"Hello"}}]}

        data: {"id":"gen-1","model":"m","choices":[{"delta":{"content":" there"},"finish_reason":"stop"}]}

        data: [DONE]

        """));

      string text = await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.Equal("Hello there", text);
    }

    [Fact]
    public async Task GetCompletionAsync_NonSuccessStatus_ReturnsApiErrorText()
    {
      var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
      {
        Content = new StringContent("""{"error":{"message":"rate limited"}}""", Encoding.UTF8, "application/json")
      });

      string text = await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.StartsWith("OpenRouter API error:", text);
      Assert.Contains("429", text);
    }

    [Fact]
    public async Task GetCompletionWithMediaAsync_ToolCallThenText_RunsToolLoopOverStreaming()
    {
      List<string> requestBodies = [];
      string[] responses =
      [
        """
        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"web_search","arguments":"{\"query\":"}}]}}]}

        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"cats\"}"}}]},"finish_reason":"tool_calls"}]}

        data: [DONE]

        """,
        """
        data: {"choices":[{"delta":{"content":"Cats are great"},"finish_reason":"stop"}]}

        data: [DONE]

        """
      ];
      var client = CreateClient(request =>
      {
        requestBodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        return SseResponse(responses[requestBodies.Count - 1]);
      });
      byte[] toolImage = [9, 8, 7];
      var toolExecutor = new StubToolExecutor(new ToolExecutionResult("search results", [toolImage]));

      CompletionResult result = await client.GetCompletionWithMediaAsync([ChatMessage.User("cats?")], Model, CancellationToken.None, toolExecutor);

      Assert.Equal("🌐 Cats are great", result.Text);
      Assert.Equal(toolImage, Assert.Single(result.Images));
      Assert.Equal(("web_search", "{\"query\":\"cats\"}"), Assert.Single(toolExecutor.Calls));
      Assert.Equal(2, requestBodies.Count);
      using JsonDocument secondBody = JsonDocument.Parse(requestBodies[1]);
      JsonElement toolMessage = secondBody.RootElement.GetProperty("messages")
        .EnumerateArray()
        .Single(m => m.GetProperty("role").GetString() == "tool");
      Assert.Equal("call_1", toolMessage.GetProperty("tool_call_id").GetString());
      Assert.Equal("search results", toolMessage.GetProperty("content").GetString());
    }

    [Fact]
    public async Task GetCompletionWithMediaAsync_ToolCallWithReasoningDetails_EchoesDetailsOnNextRequest()
    {
      List<string> requestBodies = [];
      string[] responses =
      [
        """
        data: {"choices":[{"delta":{"reasoning_details":[{"type":"reasoning.text","text":"Need to ","index":0}]}}]}

        data: {"choices":[{"delta":{"reasoning_details":[{"type":"reasoning.text","text":"search","signature":"sig","index":0}]}}]}

        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"web_search","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}

        data: [DONE]

        """,
        """
        data: {"choices":[{"delta":{"content":"done"},"finish_reason":"stop"}]}

        data: [DONE]

        """
      ];
      var client = CreateClient(request =>
      {
        requestBodies.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        return SseResponse(responses[requestBodies.Count - 1]);
      });
      var toolExecutor = new StubToolExecutor(new ToolExecutionResult("results", []));

      await client.GetCompletionWithMediaAsync([ChatMessage.User("q")], Model, CancellationToken.None, toolExecutor);

      Assert.Equal(2, requestBodies.Count);
      using JsonDocument firstBody = JsonDocument.Parse(requestBodies[0]);
      Assert.DoesNotContain(
        firstBody.RootElement.GetProperty("messages").EnumerateArray(),
        m => m.TryGetProperty("reasoning_details", out _)
      );
      using JsonDocument secondBody = JsonDocument.Parse(requestBodies[1]);
      JsonElement assistantMessage = secondBody.RootElement.GetProperty("messages")
        .EnumerateArray()
        .Single(m => m.GetProperty("role").GetString() == "assistant");
      JsonElement detail = Assert.Single(assistantMessage.GetProperty("reasoning_details").EnumerateArray());
      Assert.Equal("reasoning.text", detail.GetProperty("type").GetString());
      Assert.Equal("Need to search", detail.GetProperty("text").GetString());
      Assert.Equal("sig", detail.GetProperty("signature").GetString());
    }

    [Fact]
    public async Task GetCompletionAsync_ConnectionResetOnFirstAttempt_RetriesAndReturnsText()
    {
      int requestCount = 0;
      var client = CreateClient(_ =>
      {
        requestCount++;
        if(requestCount == 1)
        {
          throw new HttpRequestException("Error while copying content to a stream.", new IOException("Connection reset by peer"));
        }

        return SseResponse(TextSse("hi"));
      });

      string text = await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.Equal("hi", text);
      Assert.Equal(2, requestCount);
    }

    [Fact]
    public async Task GetCompletionAsync_ConnectionResetOnEveryAttempt_GivesUpAfterThreeAttempts()
    {
      int requestCount = 0;
      var client = CreateClient(_ =>
      {
        requestCount++;
        throw new HttpRequestException("Error while copying content to a stream.", new IOException("Connection reset by peer"));
      });

      string text = await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.StartsWith("OpenRouter API error:", text);
      Assert.Equal(3, requestCount);
    }

    [Fact]
    public async Task GetCompletionAsync_ServerError_DoesNotRetry()
    {
      int requestCount = 0;
      var client = CreateClient(_ =>
      {
        requestCount++;
        return new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
          Content = new StringContent("""{"error":{"message":"boom"}}""", Encoding.UTF8, "application/json")
        };
      });

      string text = await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.StartsWith("OpenRouter API error:", text);
      Assert.Contains("500", text);
      Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task GetCompletionAsync_DegenerateContentThenText_ResamplesOnce()
    {
      string[] responses = [TextSse(new string('점', 200)), TextSse("hi")];
      int requestCount = 0;
      var client = CreateClient(_ => SseResponse(responses[requestCount++]));

      string text = await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.Equal("hi", text);
      Assert.Equal(2, requestCount);
    }

    [Fact]
    public async Task GetCompletionAsync_DegenerateContentTwiceWithReasoning_FallsBackToReasoning()
    {
      string junk = new('점', 200);
      int requestCount = 0;
      var client = CreateClient(_ =>
      {
        requestCount++;
        return SseResponse($$"""
          data: {"choices":[{"delta":{"reasoning":"My thinking","content":"{{junk}}"},"finish_reason":"stop"}]}

          data: [DONE]

          """);
      });

      string text = await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.Equal("💭 My thinking", text);
      Assert.DoesNotContain('점', text);
      Assert.Equal(3, requestCount);
    }

    [Fact]
    public async Task GetCompletionAsync_MidStreamApiError_DoesNotRetry()
    {
      int requestCount = 0;
      var client = CreateClient(_ =>
      {
        requestCount++;
        return SseResponse("""
          data: {"error":{"code":429,"message":"Rate limited"},"choices":[{"delta":{"content":""},"finish_reason":"error"}]}

          data: [DONE]

          """);
      });

      string text = await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.StartsWith("OpenRouter API error:", text);
      Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task GetCompletionAsync_IOExceptionWhileReadingBody_RetriesAndReturnsText()
    {
      int requestCount = 0;
      var client = CreateClient(_ =>
      {
        requestCount++;
        if(requestCount == 1)
        {
          return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ResetStream()) };
        }

        return SseResponse(TextSse("hi"));
      });

      string text = await client.GetCompletionAsync([ChatMessage.User("hello")], Model, CancellationToken.None);

      Assert.Equal("hi", text);
      Assert.Equal(2, requestCount);
    }

    [Fact]
    public async Task GetCompletionAsync_CancelledToken_DoesNotRetry()
    {
      using var cts = new CancellationTokenSource();
      int requestCount = 0;
      var client = CreateClient(_ =>
      {
        requestCount++;
        cts.Cancel();
        throw new HttpRequestException("Error while copying content to a stream.", new IOException("Connection reset by peer"));
      });

      string text = await client.GetCompletionAsync([ChatMessage.User("hello")], Model, cts.Token);

      Assert.StartsWith("OpenRouter API error:", text);
      Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task GetCompletionWithMediaAsync_ForceFinalReturnsDegenerateContent_FallsBackToReasoning()
    {
      const string toolCallSse = """
        data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"web_search","arguments":"{}"}}]},"finish_reason":"tool_calls"}]}

        data: [DONE]

        """;
      string junkSse = $$"""
        data: {"choices":[{"delta":{"reasoning":"My thinking","content":"{{new string('점', 200)}}"},"finish_reason":"stop"}]}

        data: [DONE]

        """;
      int requestCount = 0;
      var client = CreateClient(_ =>
      {
        requestCount++;
        return SseResponse(requestCount <= 8 ? toolCallSse : junkSse);
      });
      var toolExecutor = new StubToolExecutor(new ToolExecutionResult("results", []));

      CompletionResult result = await client.GetCompletionWithMediaAsync([ChatMessage.User("q")], Model, CancellationToken.None, toolExecutor);

      Assert.Equal("🌐🌐🌐🌐🌐🌐🌐🌐 💭 My thinking", result.Text);
      Assert.Equal(9, requestCount);
    }

    private static string TextSse(string content) => $$"""
      data: {"choices":[{"delta":{"content":"{{content}}"},"finish_reason":"stop"}]}

      data: [DONE]

      """;

    private static OpenRouterClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> handler)
      => new(new HttpClient(new FuncHttpMessageHandler(handler)), "key", NullLogger<OpenRouterClient>.Instance);

    private static HttpResponseMessage SseResponse(string sse) => new(HttpStatusCode.OK)
    {
      Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
    };

    private sealed class StubToolExecutor: IToolExecutor
    {
      private readonly ToolExecutionResult _result;

      public StubToolExecutor(ToolExecutionResult result)
      {
        _result = result;
      }

      public List<(string Name, string Arguments)> Calls { get; } = [];

      public Task<IReadOnlyList<ToolDefinition>> GetToolDefinitionsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ToolDefinition>>([new ToolDefinition { Function = new FunctionDefinition { Name = "web_search" } }]);

      public Task<ToolExecutionResult> ExecuteAsync(string toolName, string arguments, CancellationToken ct)
      {
        Calls.Add((toolName, arguments));
        return Task.FromResult(_result);
      }
    }

    private sealed class ResetStream: MemoryStream
    {
      public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Connection reset by peer");

      public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => throw new IOException("Connection reset by peer");

      public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => throw new IOException("Connection reset by peer");
    }
  }
}
