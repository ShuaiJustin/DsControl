using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DsControl.Core.Devices;

namespace DsControl.Infrastructure.Isapi;

public interface IIsapiHttpClientFactory
{
    HttpClient Create(DeviceEndpoint endpoint, string password);
}

public sealed class IsapiHttpClientFactory : IIsapiHttpClientFactory
{
    public HttpClient Create(DeviceEndpoint endpoint, string password)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(password);

        var trustedFingerprint = endpoint.TrustedCertificateSha256;
        var transport = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression =
                DecompressionMethods.GZip | DecompressionMethods.Deflate,
            CheckCertificateRevocationList = false,
            Credentials = null,
            PreAuthenticate = false,
            ServerCertificateCustomValidationCallback =
                (_, certificate, _, _) => IsTrustedLeaf(certificate, trustedFingerprint),
            UseCookies = false,
            UseDefaultCredentials = false
        };
        var handler = new DigestAuthenticationHandler(
            new NetworkCredential(endpoint.Username, password))
        {
            InnerHandler = transport
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = endpoint.BaseUri,
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static bool IsTrustedLeaf(
        X509Certificate2? certificate,
        string? trustedFingerprint)
    {
        if (certificate is null
            || !IsSha256Fingerprint(trustedFingerprint))
        {
            return false;
        }

        var observed = SHA256.HashData(certificate.RawData);
        byte[] trusted;
        try
        {
            trusted = Convert.FromHexString(trustedFingerprint!);
        }
        catch (FormatException)
        {
            return false;
        }

        return observed.Length == trusted.Length
            && CryptographicOperations.FixedTimeEquals(observed, trusted);
    }

    internal static bool IsSha256Fingerprint(string? fingerprint)
    {
        if (fingerprint is null || fingerprint.Length != SHA256.HashSizeInBytes * 2)
        {
            return false;
        }

        foreach (var character in fingerprint)
        {
            if (!Uri.IsHexDigit(character))
            {
                return false;
            }
        }

        return true;
    }

    private sealed class DigestAuthenticationHandler : DelegatingHandler
    {
        private const int MaximumChallengeLength = 4096;

        private readonly NetworkCredential _credential;
        private DigestChallenge? _challenge;
        private int _nonceCount;

        public DigestAuthenticationHandler(NetworkCredential credential)
        {
            _credential = credential;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (_challenge is null)
            {
                if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
                {
                    throw new HttpRequestException(
                        "Digest authentication must be established before a state-changing request.");
                }

                using var challengeRequest = CloneReadOnlyRequest(request);
                var challengeResponse = await base.SendAsync(
                    challengeRequest,
                    cancellationToken);
                if (challengeResponse.StatusCode != HttpStatusCode.Unauthorized
                    || !TryReadDigestChallenge(challengeResponse, out var challenge))
                {
                    return challengeResponse;
                }

                challengeResponse.Dispose();
                _challenge = challenge;
            }

            request.Headers.Authorization = CreateAuthorization(request, _challenge);
            return await base.SendAsync(request, cancellationToken);
        }

        private AuthenticationHeaderValue CreateAuthorization(
            HttpRequestMessage request,
            DigestChallenge challenge)
        {
            var requestUri = request.RequestUri
                ?? throw new HttpRequestException("ISAPI request URI is missing.");
            var digestUri = requestUri.PathAndQuery;
            var nonceCount = Interlocked.Increment(ref _nonceCount)
                .ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
            var clientNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16))
                .ToLowerInvariant();
            var encoding = challenge.Utf8 ? Encoding.UTF8 : Encoding.Latin1;
            byte[]? ha1 = null;
            byte[]? ha2 = null;
            try
            {
                ha1 = ComputeHa1(
                    _credential.UserName,
                    challenge.Realm,
                    _credential.Password,
                    encoding);
                ha2 = ComputeHa2(request.Method.Method, digestUri, encoding);
                var response = ComputeDigestResponse(
                    ha1,
                    challenge.Nonce,
                    nonceCount,
                    clientNonce,
                    ha2);

                var parameters = new StringBuilder()
                    .Append("username=\"").Append(EscapeQuoted(_credential.UserName)).Append("\", ")
                    .Append("realm=\"").Append(EscapeQuoted(challenge.Realm)).Append("\", ")
                    .Append("nonce=\"").Append(EscapeQuoted(challenge.Nonce)).Append("\", ")
                    .Append("uri=\"").Append(EscapeQuoted(digestUri)).Append("\", ")
                    .Append("algorithm=MD5, ")
                    .Append("response=\"").Append(response).Append("\", ")
                    .Append("qop=auth, ")
                    .Append("nc=").Append(nonceCount).Append(", ")
                    .Append("cnonce=\"").Append(clientNonce).Append('"');
                if (challenge.Opaque is not null)
                {
                    parameters
                        .Append(", opaque=\"")
                        .Append(EscapeQuoted(challenge.Opaque))
                        .Append('"');
                }

                return new AuthenticationHeaderValue("Digest", parameters.ToString());
            }
            finally
            {
                ZeroMemory(ha1);
                ZeroMemory(ha2);
            }
        }

        private static HttpRequestMessage CloneReadOnlyRequest(HttpRequestMessage request)
        {
            var clone = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Version = request.Version,
                VersionPolicy = request.VersionPolicy
            };
            foreach (var header in request.Headers)
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            clone.Headers.Authorization = null;
            return clone;
        }

        private static bool TryReadDigestChallenge(
            HttpResponseMessage response,
            out DigestChallenge challenge)
        {
            foreach (var header in response.Headers.WwwAuthenticate)
            {
                if (!string.Equals(header.Scheme, "Digest", StringComparison.OrdinalIgnoreCase)
                    || header.Parameter is null
                    || header.Parameter.Length > MaximumChallengeLength
                    || !TryParseParameters(header.Parameter.AsSpan(), out var parameters)
                    || !parameters.TryGetValue("realm", out var realm)
                    || string.IsNullOrWhiteSpace(realm)
                    || realm.Length > 256
                    || !parameters.TryGetValue("nonce", out var nonce)
                    || string.IsNullOrWhiteSpace(nonce)
                    || nonce.Length > 256
                    || !parameters.TryGetValue("qop", out var qop)
                    || !qop.Split(',', StringSplitOptions.TrimEntries)
                        .Contains("auth", StringComparer.OrdinalIgnoreCase)
                    || (parameters.TryGetValue("algorithm", out var algorithm)
                        && !string.Equals(algorithm, "MD5", StringComparison.OrdinalIgnoreCase))
                    || (parameters.TryGetValue("opaque", out var opaqueValue)
                        && opaqueValue.Length > 512))
                {
                    continue;
                }

                parameters.TryGetValue("opaque", out var opaque);
                var utf8 = parameters.TryGetValue("charset", out var charset)
                    && string.Equals(charset, "UTF-8", StringComparison.OrdinalIgnoreCase);
                challenge = new DigestChallenge(realm, nonce, opaque, utf8);
                return true;
            }

            challenge = null!;
            return false;
        }

        private static bool TryParseParameters(
            ReadOnlySpan<char> input,
            out IReadOnlyDictionary<string, string> parameters)
        {
            var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            while (index < input.Length)
            {
                while (index < input.Length
                       && (char.IsWhiteSpace(input[index]) || input[index] == ','))
                {
                    index++;
                }

                if (index == input.Length)
                {
                    parameters = parsed;
                    return true;
                }

                var nameStart = index;
                while (index < input.Length
                       && (char.IsAsciiLetterOrDigit(input[index]) || input[index] is '-' or '_'))
                {
                    index++;
                }

                if (index == nameStart)
                {
                    parameters = parsed;
                    return false;
                }

                var name = input[nameStart..index].ToString();
                SkipWhitespace(input, ref index);
                if (index == input.Length || input[index++] != '=')
                {
                    parameters = parsed;
                    return false;
                }

                SkipWhitespace(input, ref index);
                if (!TryReadParameterValue(input, ref index, out var value)
                    || !parsed.TryAdd(name, value))
                {
                    parameters = parsed;
                    return false;
                }

                SkipWhitespace(input, ref index);
                if (index < input.Length && input[index] != ',')
                {
                    parameters = parsed;
                    return false;
                }
            }

            parameters = parsed;
            return true;
        }

        private static bool TryReadParameterValue(
            ReadOnlySpan<char> input,
            ref int index,
            out string value)
        {
            if (index < input.Length && input[index] == '"')
            {
                index++;
                var builder = new StringBuilder();
                while (index < input.Length)
                {
                    var character = input[index++];
                    if (character == '"')
                    {
                        value = builder.ToString();
                        return true;
                    }

                    if (character == '\\')
                    {
                        if (index == input.Length)
                        {
                            break;
                        }

                        character = input[index++];
                    }

                    if (char.IsControl(character))
                    {
                        break;
                    }

                    builder.Append(character);
                }

                value = string.Empty;
                return false;
            }

            var valueStart = index;
            while (index < input.Length && input[index] != ',')
            {
                index++;
            }

            value = input[valueStart..index].Trim().ToString();
            return value.Length > 0 && !value.Any(char.IsControl);
        }

        private static void SkipWhitespace(ReadOnlySpan<char> input, ref int index)
        {
            while (index < input.Length && char.IsWhiteSpace(input[index]))
            {
                index++;
            }
        }

        private static string EscapeQuoted(string value)
        {
            var builder = new StringBuilder(value.Length);
            foreach (var character in value)
            {
                if (char.IsControl(character))
                {
                    throw new HttpRequestException("Digest authentication data is invalid.");
                }

                if (character is '\\' or '"')
                {
                    builder.Append('\\');
                }

                builder.Append(character);
            }

            return builder.ToString();
        }

        private static byte[] ComputeHa1(
            string username,
            string realm,
            string password,
            Encoding encoding)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var buffer = ArrayPool<byte>.Shared.Rent(256);
            try
            {
                AppendEncoded(hash, encoding, username, buffer);
                hash.AppendData(":"u8);
                AppendEncoded(hash, encoding, realm, buffer);
                hash.AppendData(":"u8);
                AppendEncoded(hash, encoding, password, buffer);
                return hash.GetHashAndReset();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static byte[] ComputeHa2(
            string method,
            string digestUri,
            Encoding encoding)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var buffer = ArrayPool<byte>.Shared.Rent(256);
            try
            {
                AppendEncoded(hash, encoding, method, buffer);
                hash.AppendData(":"u8);
                AppendEncoded(hash, encoding, digestUri, buffer);
                return hash.GetHashAndReset();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static string ComputeDigestResponse(
            ReadOnlySpan<byte> ha1,
            string nonce,
            string nonceCount,
            string clientNonce,
            ReadOnlySpan<byte> ha2)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            var encodingBuffer = ArrayPool<byte>.Shared.Rent(256);
            var hexBuffer = new byte[MD5.HashSizeInBytes * 2];
            byte[]? responseHash = null;
            try
            {
                WriteLowercaseHex(ha1, hexBuffer);
                hash.AppendData(hexBuffer);
                hash.AppendData(":"u8);
                AppendEncoded(hash, Encoding.ASCII, nonce, encodingBuffer);
                hash.AppendData(":"u8);
                AppendEncoded(hash, Encoding.ASCII, nonceCount, encodingBuffer);
                hash.AppendData(":"u8);
                AppendEncoded(hash, Encoding.ASCII, clientNonce, encodingBuffer);
                hash.AppendData(":auth:"u8);
                WriteLowercaseHex(ha2, hexBuffer);
                hash.AppendData(hexBuffer);
                responseHash = hash.GetHashAndReset();
                return Convert.ToHexString(responseHash).ToLowerInvariant();
            }
            finally
            {
                ZeroMemory(responseHash);
                CryptographicOperations.ZeroMemory(hexBuffer);
                CryptographicOperations.ZeroMemory(encodingBuffer);
                ArrayPool<byte>.Shared.Return(encodingBuffer);
            }
        }

        private static void AppendEncoded(
            IncrementalHash hash,
            Encoding encoding,
            ReadOnlySpan<char> value,
            byte[] buffer)
        {
            var encoder = encoding.GetEncoder();
            bool completed;
            do
            {
                encoder.Convert(
                    value,
                    buffer,
                    flush: true,
                    out var charsUsed,
                    out var bytesUsed,
                    out completed);
                hash.AppendData(buffer.AsSpan(0, bytesUsed));
                value = value[charsUsed..];
            }
            while (!completed);
        }

        private static void WriteLowercaseHex(
            ReadOnlySpan<byte> source,
            Span<byte> destination)
        {
            const string LowercaseHex = "0123456789abcdef";
            if (destination.Length != source.Length * 2)
            {
                throw new ArgumentException("Digest hex buffer has an invalid length.", nameof(destination));
            }

            for (var index = 0; index < source.Length; index++)
            {
                destination[index * 2] = (byte)LowercaseHex[source[index] >> 4];
                destination[(index * 2) + 1] = (byte)LowercaseHex[source[index] & 0x0f];
            }
        }

        private static void ZeroMemory(byte[]? buffer)
        {
            if (buffer is not null)
            {
                CryptographicOperations.ZeroMemory(buffer);
            }
        }

        private sealed record DigestChallenge(
            string Realm,
            string Nonce,
            string? Opaque,
            bool Utf8);
    }
}
