// Copyright (c) Martin Costello, 2019. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Mime;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MartinCostello.Testing.AwsLambdaTestServer;

/// <summary>
/// A class representing a handler for AWS Lambda runtime HTTP requests. This class cannot be inherited.
/// </summary>
internal sealed class RuntimeHandler : IDisposable
{
    /// <summary>
    /// The cancellation token that is signalled when request listening should stop. This field is read-only.
    /// </summary>
    private readonly CancellationToken _cancellationToken;

    /// <summary>
    /// The test server's options. This field is read-only.
    /// </summary>
    private readonly LambdaTestServerOptions _options;

    /// <summary>
    /// The channel of function requests to process. This field is read-only.
    /// </summary>
    private readonly Channel<LambdaTestRequest> _requests;

    /// <summary>
    /// A dictionary containing channels for the responses for enqueued requests. This field is read-only.
    /// </summary>
    private readonly ConcurrentDictionary<string, ResponseContext> _responses;

    /// <summary>
    /// Whether the instance has been disposed.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RuntimeHandler"/> class.
    /// </summary>
    /// <param name="options">The test server's options.</param>
    /// <param name="cancellationToken">The cancellation token that is signalled when request listening should stop.</param>
    internal RuntimeHandler(LambdaTestServerOptions options, CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        _options = options;

        // Support multi-threaded access to the request queue, although the default
        // usage scenario would be a single reader and writer from a test method.
        var channelOptions = new UnboundedChannelOptions()
        {
            SingleReader = false,
            SingleWriter = false,
        };

        _requests = Channel.CreateUnbounded<LambdaTestRequest>(channelOptions);
        _responses = new ConcurrentDictionary<string, ResponseContext>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Finalizes an instance of the <see cref="RuntimeHandler"/> class.
    /// </summary>
    ~RuntimeHandler() => Dispose(false);

    /// <summary>
    /// Gets or sets the logger to use.
    /// </summary>
    internal ILogger Logger { get; set; } = NullLogger.Instance;

    /// <summary>
    /// Gets an optional delegate to invoke when an invocation has completed being handled.
    /// </summary>
    internal required Func<string, bool, ValueTask> OnInvocationHandled { get; init; }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Enqueues a request for the Lambda function to process as an asynchronous operation.
    /// </summary>
    /// <param name="request">The request to invoke the function with.</param>
    /// <param name="cancellationToken">The cancellation token to use when enqueuing the item.</param>
    /// <returns>
    /// A <see cref="Task"/> representing the asynchronous operation to enqueue the request
    /// which returns a channel reader which completes once the request is processed by the function.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// A request with the Id specified by <paramref name="request"/> is currently in-flight.
    /// </exception>
    internal async Task<ChannelReader<LambdaTestResponse>> EnqueueAsync(
        LambdaTestRequest request,
        CancellationToken cancellationToken)
    {
        // There is only one response per request, so the channel is bounded to one item
        var channel = Channel.CreateBounded<LambdaTestResponse>(1);
        var context = new ResponseContext(channel);

        if (!_responses.TryAdd(request.AwsRequestId, context))
        {
            throw new InvalidOperationException($"A request with AWS request Id '{request.AwsRequestId}' is currently in-flight.");
        }

        // Enqueue the request for the Lambda runtime to process
        await _requests.Writer.WriteAsync(request, cancellationToken).ConfigureAwait(false);

        // Return the reader to the caller to await the function being handled
        return channel.Reader;
    }

    /// <summary>
    /// Handles a request for the next invocation for the Lambda function.
    /// </summary>
    /// <param name="httpContext">The HTTP context.</param>
    /// <returns>
    /// A <see cref="Task"/> representing the asynchronous operation to get the next invocation request.
    /// </returns>
    internal async Task HandleNextAsync(HttpContext httpContext)
    {
        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation(
                "Waiting for new request for Lambda function with ARN {FunctionArn}.",
                _options.FunctionArn);
        }

        LambdaTestRequest request;

        try
        {
            // Additionally cancel the listen loop if the processing is stopped
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(httpContext.RequestAborted, _cancellationToken);

            // Wait for a request to process
            request = await _requests.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException)
        {
            if (Logger.IsEnabled(LogLevel.Information))
            {
                Logger.LogInformation(
                    ex,
                    "Stopped listening for additional requests for Lambda function with ARN {FunctionArn}.",
                    _options.FunctionArn);
            }

            // Throw back into LambdaBootstrap, which will then stop processing.
            // See https://github.com/aws/aws-lambda-dotnet/pull/540 for details of the change.
            throw;
        }

        // Write the response for the Lambda runtime to pass to the function to invoke
        string traceId = GenerateTraceId();

        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation(
                "Invoking Lambda function with ARN {FunctionArn} for request Id {AwsRequestId} and trace Id {AwsTraceId}.",
                _options.FunctionArn,
                request.AwsRequestId,
                traceId);
        }

        // These headers are required, as otherwise an exception is thrown
        httpContext.Response.Headers["Lambda-Runtime-Aws-Request-Id"] = request.AwsRequestId;
        httpContext.Response.Headers["Lambda-Runtime-Invoked-Function-Arn"] = _options.FunctionArn;

        // These headers are optional
        httpContext.Response.Headers["Lambda-Runtime-Trace-Id"] = traceId;

        if (request.ClientContext != null)
        {
            httpContext.Response.Headers["Lambda-Runtime-Client-Context"] = request.ClientContext;
        }

        if (request.CognitoIdentity != null)
        {
            httpContext.Response.Headers["Lambda-Runtime-Cognito-Identity"] = request.CognitoIdentity;
        }

        var deadline = DateTimeOffset.UtcNow.Add(_options.FunctionTimeout).ToUnixTimeMilliseconds();

        // Record the current time for the response to have the duration measured
        _responses[request.AwsRequestId].StartTimestamp = Stopwatch.GetTimestamp();

        httpContext.Response.Headers["Lambda-Runtime-Deadline-Ms"] = deadline.ToString(CultureInfo.InvariantCulture);

        httpContext.Response.ContentType = MediaTypeNames.Application.Json;
        httpContext.Response.StatusCode = StatusCodes.Status200OK;

        await httpContext.Response.BodyWriter.WriteAsync(request.Content, httpContext.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles an successful response for an invocation of the Lambda function.
    /// </summary>
    /// <param name="httpContext">The HTTP context.</param>
    /// <returns>
    /// A <see cref="Task"/> representing the asynchronous operation to handle the response.
    /// </returns>
    internal async Task HandleResponseAsync(HttpContext httpContext)
    {
        string? awsRequestId = httpContext.Request.RouteValues["AwsRequestId"] as string;

        byte[] content = await ReadContentAsync(httpContext, httpContext.RequestAborted).ConfigureAwait(false);

        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation(
                "Invoked Lambda function with ARN {FunctionArn} for request Id {AwsRequestId}: {ResponseContent}.",
                _options.FunctionArn,
                awsRequestId,
                ToString(content));
        }

        CompleteRequestChannel(
            awsRequestId!,
            content,
            isSuccessful: true);

        httpContext.Response.StatusCode = StatusCodes.Status204NoContent;

        await OnInvocationHandled(awsRequestId!, true).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles an error response for an invocation of the Lambda function.
    /// </summary>
    /// <param name="httpContext">The HTTP context.</param>
    /// <returns>
    /// A <see cref="Task"/> representing the asynchronous operation to handle the response.
    /// </returns>
    internal async Task HandleInvocationErrorAsync(HttpContext httpContext)
    {
        string? awsRequestId = httpContext.Request.RouteValues["AwsRequestId"] as string;

        byte[] content = await ReadContentAsync(httpContext, httpContext.RequestAborted).ConfigureAwait(false);

        if (Logger.IsEnabled(LogLevel.Error))
        {
            Logger.LogError(
                "Error invoking Lambda function with ARN {FunctionArn} for request Id {AwsRequestId}: {ErrorContent}",
                _options.FunctionArn,
                awsRequestId,
                ToString(content));
        }

        CompleteRequestChannel(
            awsRequestId!,
            content,
            isSuccessful: false);

        httpContext.Response.StatusCode = StatusCodes.Status204NoContent;

        await OnInvocationHandled(awsRequestId!, false).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles an error response for the failed initialization of the Lambda function.
    /// </summary>
    /// <param name="httpContext">The HTTP context.</param>
    /// <returns>
    /// A <see cref="Task"/> representing the asynchronous operation to handle the response.
    /// </returns>
    internal async Task HandleInitializationErrorAsync(HttpContext httpContext)
    {
        byte[] content = await ReadContentAsync(httpContext, httpContext.RequestAborted).ConfigureAwait(false);

        if (Logger.IsEnabled(LogLevel.Error))
        {
            Logger.LogError(
                "Error initializing Lambda function with ARN {FunctionArn}: {ErrorContent}",
                _options.FunctionArn,
                ToString(content));
        }

        httpContext.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// Generates a valid trace identifier for AWS X-Ray.
    /// </summary>
    /// <returns>
    /// The generated trace identifier.
    /// </returns>
    /// <remarks>
    /// See https://docs.aws.amazon.com/xray/latest/devguide/xray-api-sendingdata.html#xray-api-traceids.
    /// </remarks>
    private static string GenerateTraceId()
    {
        const int IdentifierLength = 96 / 8;

        var epoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Span<byte> buffer = stackalloc byte[IdentifierLength];
        RandomNumberGenerator.Fill(buffer);

        Span<char> identifier = stackalloc char[IdentifierLength * 2];
        Convert.TryToHexStringLower(buffer, identifier, out _);

        return string.Create(CultureInfo.InvariantCulture, $"Root=1-{epoch:x8}-{identifier}");
    }

    /// <summary>
    /// Reads the HTTP request body as an asynchronous operation.
    /// </summary>
    /// <param name="httpContext">The HTTP request to read the body from.</param>
    /// <param name="cancellationToken">The cancellation token to use.</param>
    /// <returns>
    /// A <see cref="Task"/> representing the asynchronous operation to read the
    /// request body that returns a byte array containing the request content.
    /// </returns>
    private static async Task<byte[]> ReadContentAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        var request = httpContext.Request;

        if (request.ContentLength is { } length && CanReadIntoArray(httpContext, length))
        {
            if (length is 0)
            {
                return [];
            }

            byte[] content = GC.AllocateUninitializedArray<byte>((int)length);

            await request.Body.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);

            return content;
        }

        var reader = request.BodyReader;

        while (true)
        {
            var result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            var buffer = result.Buffer;

            if (result.IsCompleted)
            {
                byte[] content = buffer.ToArray();
                reader.AdvanceTo(buffer.End);

                return content;
            }

            reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    /// <summary>
    /// Returns whether a request body of the specified length can be read directly into an array.
    /// </summary>
    /// <param name="httpContext">The HTTP context.</param>
    /// <param name="length">The length of the request body.</param>
    /// <returns>
    /// <see langword="true"/> if an array can be allocated for the request body; otherwise <see langword="false"/>.
    /// </returns>
    private static bool CanReadIntoArray(HttpContext httpContext, long length)
    {
        // The server only enforces any limit on the size of the request body when it
        // is first read, so do not allocate an array for a request it is going to reject.
        long limit = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>()?.MaxRequestBodySize ?? Array.MaxLength;
        return length <= Math.Min(limit, Array.MaxLength);
    }

    /// <summary>
    /// Converts the specified byte array to a string.
    /// </summary>
    /// <param name="content">The array to convert to a string.</param>
    /// <returns>
    /// The UTF-8 representation of <paramref name="content"/>.
    /// </returns>
    private static string ToString(byte[] content) => Encoding.UTF8.GetString(content);

    /// <summary>
    /// Completes the request channel for the specified request.
    /// </summary>
    /// <param name="awsRequestId">The AWS request Id to complete the response for.</param>
    /// <param name="content">The raw content associated with the request's response.</param>
    /// <param name="isSuccessful">Whether the response indicates the request was successfully handled.</param>
    private void CompleteRequestChannel(
        string awsRequestId,
        byte[] content,
        bool isSuccessful)
    {
        if (!_responses.TryRemove(awsRequestId, out var context))
        {
            throw new InvalidOperationException($"Failed to complete channel for AWS request Id {awsRequestId}.");
        }

        TimeSpan duration = Stopwatch.GetElapsedTime(context.StartTimestamp);

        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation(
                "Completed processing AWS request Id {AwsRequestId} for Lambda function with ARN {FunctionArn} in {FunctionDuration} milliseconds.",
                awsRequestId,
                _options.FunctionArn,
                (long)duration.TotalMilliseconds);
        }

        // Make the response available to read by the enqueuer. If we got as far as having
        // content to write (i.e. the handler completed), then always complete the channel.
        // The channel is only ever written to once and has capacity for that item, so the
        // write can only fail to complete synchronously if the channel was already completed.
        var response = new LambdaTestResponse(content, isSuccessful, duration);

        if (!context.Channel.Writer.TryWrite(response))
        {
            throw new ChannelClosedException();
        }

        // Mark the channel as complete as there will be no more responses written
        context.Channel.Writer.Complete();
    }

    private void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                // Complete the channels so that any callers who do not know
                // the server has been disposed do not wait indefinitely for a
                // channel to complete that will now never be written to again.
                _requests.Writer.TryComplete();

                var contexts = _responses.Values;
                _responses.Clear();

                foreach (var context in contexts)
                {
                    context.Channel.Writer.TryComplete();
                }
            }

            _disposed = true;
        }
    }

    private sealed class ResponseContext
    {
        internal ResponseContext(Channel<LambdaTestResponse> channel)
        {
            Channel = channel;
        }

        internal Channel<LambdaTestResponse> Channel { get; }

        internal long StartTimestamp { get; set; }
    }
}
