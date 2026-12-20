// Copyright (c) Martin Costello, 2019. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Net;

namespace MartinCostello.Testing.AwsLambdaTestServer;

[Collection<LambdaTestServerCollection>]
public class RuntimeApiTests
{
    public static TheoryData<int, bool, bool> ContentCases()
    {
        var cases = new TheoryData<int, bool, bool>();

        foreach (int length in (int[])[0, 1, 4096, 100_000, 1024 * 1024])
        {
            foreach (bool chunked in (bool[])[false, true])
            {
                foreach (bool http in (bool[])[false, true])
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
}
