// Copyright (c) Martin Costello, 2019. All rights reserved.
// Licensed under the Apache 2.0 license. See the LICENSE file in the project root for full license information.

using System.ComponentModel;

namespace MartinCostello.Testing.AwsLambdaTestServer;

/// <summary>
/// A class containing extension methods for the <see cref="LambdaTestResponse"/> class. This class cannot be inherited.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class LambdaTestResponseExtensions
{
    /// <summary>
    /// Reads the content of the specified response as a string as an asynchronous operation.
    /// </summary>
    /// <param name="response">The response to read as a string.</param>
    /// <returns>
    /// A <see cref="Task{TResult}"/> representing the asynchronous operation to
    /// read the content of the specified response as a <see langword="string"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="response"/> is <see langword="null"/>.
    /// </exception>
    public static async Task<string> ReadAsStringAsync(this LambdaTestResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        ReadOnlySpan<byte> content = response.Content;

        // A leading 0xFE, 0xFF or 0x00 byte may be a UTF-16 or UTF-32 byte order
        // mark, so leave detecting the encoding of the content to StreamReader.
        if (content.Length > 1 && content[0] is 0xFE or 0xFF or 0x00)
        {
            using var stream = new MemoryStream(response.Content);
            using var reader = new StreamReader(stream);

            return await reader.ReadToEndAsync().ConfigureAwait(false);
        }

        // Otherwise the content is UTF-8, so decode it directly without the
        // overhead of the intermediate buffers of a stream and a reader.
        if (content.StartsWith(Encoding.UTF8.Preamble))
        {
            content = content[Encoding.UTF8.Preamble.Length..];
        }

        return Encoding.UTF8.GetString(content);
    }
}
