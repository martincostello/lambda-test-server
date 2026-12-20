// Copyright (c) Martin Costello, 2019. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MartinCostello.Testing.AwsLambdaTestServer;

[Collection<LambdaTestServerCollection>]
public class RuntimeApiTests
{
    public static TheoryData<int, bool, bool> ContentCases()
    {
        var cases = new TheoryData<int, bool, bool>();

        int[] lengths = [0, 1, 4096, 100_000, 1024 * 1024];
        bool[] values = [false, true];

        foreach (int length in lengths)
        {
            foreach (bool chunked in values)
            {
                foreach (bool http in values)
                {
                    cases.Add(length, chunked, http);
                }
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(ContentCases))]
    public async Task Response_Content_Is_Read_Correctly(int length, bool chunked, bool http)
    {
        // Arrange
        byte[] expected = new byte[length];

        using LambdaTestServer server = http ? new HttpLambdaTestServer() : new LambdaTestServer();
        await server.StartAsync(TestContext.Current.CancellationToken);

        using HttpContent content = chunked ? new UnknownLengthContent(expected) : new ByteArrayContent(expected);

        // Act
        var actual = await InvokeAsync(server, content, successful: true);

        // Assert
        actual.IsSuccessful.ShouldBeTrue();
        actual.Content.ShouldBe(expected);
    }

    [Theory]
    [MemberData(nameof(ContentCases))]
    public async Task Error_Content_Is_Read_Correctly(int length, bool chunked, bool http)
    {
        // Arrange
        byte[] expected = new byte[length];

        using LambdaTestServer server = http ? new HttpLambdaTestServer() : new LambdaTestServer();
        await server.StartAsync(TestContext.Current.CancellationToken);

        using HttpContent content = chunked ? new UnknownLengthContent(expected) : new ByteArrayContent(expected);

        // Act
        var actual = await InvokeAsync(server, content, successful: false);

        // Assert
        actual.IsSuccessful.ShouldBeFalse();
        actual.Content.ShouldBe(expected);
    }

    [Fact]
    public async Task Next_Invocation_Returns_Expected_Headers()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;

        using var server = new LambdaTestServer();
        await server.StartAsync(cancellationToken);

        var context = await server.EnqueueAsync("""{"foo":"bar"}""");

        using var client = server.CreateClient();

        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Act
        using var response = await client.GetAsync("/2018-06-01/runtime/invocation/next", cancellationToken);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(cancellationToken)).ShouldBe("""{"foo":"bar"}""");

        response.Headers.GetValues("Lambda-Runtime-Aws-Request-Id").ShouldBe([context.Request.AwsRequestId]);
        response.Headers.GetValues("Lambda-Runtime-Invoked-Function-Arn").ShouldBe([server.Options.FunctionArn]);

        string traceId = response.Headers.GetValues("Lambda-Runtime-Trace-Id").ShouldHaveSingleItem();
        traceId.ShouldMatch("^Root=1-[0-9a-f]{8}-[0-9a-f]{24}$");

        long epoch = long.Parse(traceId.AsSpan(7, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        epoch.ShouldBeInRange((before / 1000) - 1, (before / 1000) + 60);

        string deadline = response.Headers.GetValues("Lambda-Runtime-Deadline-Ms").ShouldHaveSingleItem();
        deadline.ShouldMatch("^[0-9]+$");

        long timeout = (long)server.Options.FunctionTimeout.TotalMilliseconds;
        long.Parse(deadline, CultureInfo.InvariantCulture).ShouldBeInRange(before + timeout, before + timeout + 60_000);
    }

    [Fact]
    public async Task Next_Invocation_Returns_Unique_Trace_Ids()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;

        using var server = new LambdaTestServer();
        await server.StartAsync(cancellationToken);

        using var client = server.CreateClient();

        var traceIds = new HashSet<string>();

        // Act
        for (int i = 0; i < 10; i++)
        {
            await server.EnqueueAsync("{}");

            using var response = await client.GetAsync("/2018-06-01/runtime/invocation/next", cancellationToken);

            traceIds.Add(response.Headers.GetValues("Lambda-Runtime-Trace-Id").ShouldHaveSingleItem());
        }

        // Assert
        traceIds.Count.ShouldBe(10);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("61", "a")]
    [InlineData("00", "\0")]
    [InlineData("FF", "\uFFFD")]
    [InlineData("7B7D", "{}")]
    [InlineData("0061", "\0a")]
    [InlineData("EFBBBF", "")]
    [InlineData("EFBB", "\uFFFD")]
    [InlineData("EFBBBF7B7D", "{}")]
    [InlineData("22C3A9E282AC F09F9880 22", "\"\u00E9\u20AC\U0001F600\"")]
    [InlineData("EFBBBF 22C3A9E282AC F09F9880 22", "\"\u00E9\u20AC\U0001F600\"")]
    [InlineData("61 FF 62 C3", "a\uFFFDb\uFFFD")]
    [InlineData("FFFE 7B00 7D00", "{}")]
    [InlineData("FEFF 007B 007D", "{}")]
    [InlineData("FFFE0000 7B000000 7D000000", "{}")]
    [InlineData("0000FEFF 0000007B 0000007D", "{}")]
    public async Task ReadAsStringAsync_Decodes_Content(string hex, string expected)
    {
        // Arrange
        byte[] bytes = Convert.FromHexString(hex.Replace(" ", string.Empty, StringComparison.Ordinal));

        using var server = new LambdaTestServer();
        await server.StartAsync(TestContext.Current.CancellationToken);

        using var content = new ByteArrayContent(bytes);
        var response = await InvokeAsync(server, content, successful: true);

        // Act
        string actual = await response.ReadAsStringAsync();

        // Assert
        actual.ShouldBe(expected);

        // The result should be the same as from the well-known way of reading text from a stream
        using var stream = new MemoryStream(bytes);
        using var reader = new StreamReader(stream);

        actual.ShouldBe(await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true, LogLevel.Information, "Invoked Lambda function with ARN my-function-arn for request Id my-request-id: {\"foo\":\"bar\"}.")]
    [InlineData(false, LogLevel.Error, "Error invoking Lambda function with ARN my-function-arn for request Id my-request-id: {\"foo\":\"bar\"}")]
    public async Task Invocations_Are_Logged(bool successful, LogLevel expectedLevel, string expectedMessage)
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;

        using var logs = new CapturingLoggerProvider();

        var options = new LambdaTestServerOptions()
        {
            Configure = (services) => services.AddLogging((builder) => builder.AddProvider(logs)),
            FunctionArn = "my-function-arn",
        };

        using var server = new LambdaTestServer(options);
        await server.StartAsync(cancellationToken);

        var context = await server.EnqueueAsync(new LambdaTestRequest("{}"u8.ToArray(), "my-request-id"));

        using var client = server.CreateClient();

        // Act
        using (var next = await client.GetAsync("/2018-06-01/runtime/invocation/next", cancellationToken))
        {
            next.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using var content = new StringContent("""{"foo":"bar"}""");
        string requestUri = $"/2018-06-01/runtime/invocation/my-request-id/{(successful ? "response" : "error")}";

        using (var response = await client.PostAsync(requestUri, content, cancellationToken))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        // Assert
        context.Response.TryRead(out _).ShouldBeTrue();

        var actual = logs.EntriesFor("MartinCostello.Testing.AwsLambdaTestServer.RuntimeHandler");

        actual.Count.ShouldBe(4);

        actual[0].ShouldBe((LogLevel.Information, "Waiting for new request for Lambda function with ARN my-function-arn."));

        actual[1].Level.ShouldBe(LogLevel.Information);
        actual[1].Message.ShouldMatch("^Invoking Lambda function with ARN my-function-arn for request Id my-request-id and trace Id Root=1-[0-9a-f]{8}-[0-9a-f]{24}\\.$");

        actual[2].ShouldBe((expectedLevel, expectedMessage));

        actual[3].Level.ShouldBe(LogLevel.Information);
        actual[3].Message.ShouldMatch("^Completed processing AWS request Id my-request-id for Lambda function with ARN my-function-arn in [0-9]+ milliseconds\\.$");
    }

    [Fact]
    public async Task Initialization_Errors_Are_Logged()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;

        using var logs = new CapturingLoggerProvider();

        var options = new LambdaTestServerOptions()
        {
            Configure = (services) => services.AddLogging((builder) => builder.AddProvider(logs)),
            FunctionArn = "my-function-arn",
        };

        using var server = new LambdaTestServer(options);
        await server.StartAsync(cancellationToken);

        using var client = server.CreateClient();
        using var content = new StringContent("Something went wrong");

        // Act
        using (var response = await client.PostAsync("/2018-06-01/runtime/init/error", content, cancellationToken))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        // Assert
        var actual = logs.EntriesFor("MartinCostello.Testing.AwsLambdaTestServer.RuntimeHandler");

        actual.ShouldBe([(LogLevel.Error, "Error initializing Lambda function with ARN my-function-arn: Something went wrong")]);
    }

    [Fact]
    public async Task Invocations_Are_Not_Logged_If_Logging_Is_Disabled()
    {
        // Arrange
        using var logs = new CapturingLoggerProvider();

        var options = new LambdaTestServerOptions()
        {
            Configure = (services) => services.AddLogging((builder) => builder.AddProvider(logs).SetMinimumLevel(LogLevel.None)),
        };

        using var server = new LambdaTestServer(options);
        await server.StartAsync(TestContext.Current.CancellationToken);

        using var content = new StringContent("{}");

        // Act
        var actual = await InvokeAsync(server, content, successful: true);

        // Assert
        actual.IsSuccessful.ShouldBeTrue();
        logs.EntriesFor("MartinCostello.Testing.AwsLambdaTestServer.RuntimeHandler").ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Response_Content_Is_Rejected_If_Too_Large(bool chunked)
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;

        using var server = new HttpLambdaTestServer(
            (services) => services.Configure<KestrelServerOptions>((options) => options.Limits.MaxRequestBodySize = 1024));

        await server.StartAsync(cancellationToken);

        var context = await server.EnqueueAsync("{}");

        using var client = server.CreateClient();

        using (var next = await client.GetAsync("/2018-06-01/runtime/invocation/next", cancellationToken))
        {
            next.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        byte[] bytes = new byte[4096];
        using HttpContent content = chunked ? new UnknownLengthContent(bytes) : new ByteArrayContent(bytes);

        // Act
        using var response = await client.PostAsync(
            $"/2018-06-01/runtime/invocation/{context.Request.AwsRequestId}/response",
            content,
            cancellationToken);

        // Assert
        response.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        context.Response.TryRead(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task StartAsync_Disposes_Of_Application_If_Logger_Cannot_Be_Created()
    {
        // Arrange
        using var logs = new CapturingLoggerProvider()
        {
            ThrowForCategory = "MartinCostello.Testing.AwsLambdaTestServer.RuntimeHandler",
        };

        // Register the provider with a factory so that the service provider owns it and disposes of it
        using var server = new LambdaTestServer(
            (services) => services.AddSingleton<ILoggerProvider>((_) => logs));

        // Act
        await Should.ThrowAsync<InvalidOperationException>(
            () => server.StartAsync(TestContext.Current.CancellationToken));

        // Assert
        server.IsStarted.ShouldBeFalse();
        logs.IsDisposed.ShouldBeTrue();
    }

    private static async Task<LambdaTestResponse> InvokeAsync(LambdaTestServer server, HttpContent content, bool successful)
    {
        var cancellationToken = TestContext.Current.CancellationToken;

        var context = await server.EnqueueAsync("{}");

        using var client = server.CreateClient();

        using (var next = await client.GetAsync("/2018-06-01/runtime/invocation/next", cancellationToken))
        {
            next.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        string requestUri = $"/2018-06-01/runtime/invocation/{context.Request.AwsRequestId}/{(successful ? "response" : "error")}";

        using var response = await client.PostAsync(requestUri, content, cancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        context.Response.TryRead(out var result).ShouldBeTrue();
        context.Response.Completion.IsCompleted.ShouldBeTrue();

        return result.ShouldNotBeNull();
    }

    private sealed class UnknownLengthContent(byte[] content) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            // Write the content in pieces to exercise the content arriving over multiple reads
            foreach (var chunk in content.Chunk(16_000))
            {
                await stream.WriteAsync(chunk);
                await stream.FlushAsync();
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(string Category, LogLevel Level, string Message)> _entries = new();

        public bool IsDisposed { get; private set; }

        public string? ThrowForCategory { get; set; }

        public ILogger CreateLogger(string categoryName)
        {
            return categoryName == ThrowForCategory
                ? throw new InvalidOperationException($"Cannot create logger for {categoryName}.")
                : new CapturingLogger(categoryName, _entries);
        }

        public void Dispose() => IsDisposed = true;

        public IReadOnlyList<(LogLevel Level, string Message)> EntriesFor(string categoryName)
            => [.. _entries.Where((p) => p.Category == categoryName).Select((p) => (p.Level, p.Message))];

        private sealed class CapturingLogger(
            string categoryName,
            ConcurrentQueue<(string Category, LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel is not LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue((categoryName, logLevel, formatter(state, exception)));
        }
    }
}
