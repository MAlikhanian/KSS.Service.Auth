using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace KSS.Service.Service
{
    /// <summary>
    /// Signs the service token Auth presents to Person's [ServiceOnly("auth")] routes: an ES256 JWT in the frozen
    /// format (Person contract §6). A FRESH token per call: iat = now, exp = iat + 300 s, no jti.
    ///
    /// Configuration (names only; values come from the deployment env, the private key from the cred store):
    ///   ServiceAuth:SigningPrivateKeyPem  (env ServiceAuth__SigningPrivateKeyPem)  PKCS#8 EC P-256 private key, PEM
    ///   ServiceAuth:SigningKid            (env ServiceAuth__SigningKid)            the kid Person looks up
    ///   ServiceAuth:SigningRequired       (env ServiceAuth__SigningRequired)       true = a missing key refuses start
    ///
    /// Fail-closed: a key that is present but malformed, not P-256, or without its private part, an empty kid, or
    /// a missing key while required, throws. Startup builds the signer before serving, so the service refuses to
    /// start. Without a key (and not required) the signer is disabled and no token is sent. The key and the token
    /// are never logged.
    /// </summary>
    public sealed class ServiceTokenSigner
    {
        public const string Issuer = "auth-service";
        public const string Audience = "person-signup";
        public const string Svc = "auth";
        public const string Subject = "auth-service";
        public const int LifetimeSeconds = 300;

        public const string PrivateKeyPemKey = "ServiceAuth:SigningPrivateKeyPem";
        public const string KidKey = "ServiceAuth:SigningKid";
        public const string RequiredKey = "ServiceAuth:SigningRequired";

        private const string P256Oid = "1.2.840.10045.3.1.7";

        private readonly ECDsa? _key;
        private readonly TimeProvider _clock;
        private readonly object _signLock = new();

        /// <summary>The kid tokens are signed under, or null when disabled.</summary>
        public string? Kid { get; }

        /// <summary>False when no key is configured: no token is created.</summary>
        public bool Enabled => _key != null;

        private ServiceTokenSigner(ECDsa? key, string? kid, TimeProvider clock)
        {
            _key = key;
            Kid = kid;
            _clock = clock;
        }

        public static ServiceTokenSigner FromConfiguration(IConfiguration configuration, TimeProvider? clock = null)
        {
            clock ??= TimeProvider.System;
            var requiredRaw = configuration[RequiredKey];
            var required = false;
            if (!string.IsNullOrWhiteSpace(requiredRaw) && !bool.TryParse(requiredRaw.Trim(), out required))
                throw new InvalidOperationException($"{RequiredKey} must be true or false; refusing to start.");

            var pem = configuration[PrivateKeyPemKey];
            var kid = configuration[KidKey]?.Trim();

            if (string.IsNullOrWhiteSpace(pem))
            {
                if (required)
                    throw new InvalidOperationException($"{PrivateKeyPemKey} is missing while {RequiredKey} is true; refusing to start.");
                return new ServiceTokenSigner(null, null, clock);
            }

            if (string.IsNullOrEmpty(kid))
                throw new InvalidOperationException($"{KidKey} is empty while a signing key is configured; refusing to start.");

            var key = ECDsa.Create();
            try
            {
                key.ImportFromPem(pem);
            }
            catch (Exception)
            {
                // The import exception is not passed on: its message could quote key material.
                key.Dispose();
                throw new InvalidOperationException($"{PrivateKeyPemKey} is not a readable EC private key; refusing to start.");
            }

            ECParameters parameters;
            try
            {
                parameters = key.ExportParameters(includePrivateParameters: true);
            }
            catch (CryptographicException)
            {
                key.Dispose();
                throw new InvalidOperationException($"{PrivateKeyPemKey} holds no private key; refusing to start.");
            }

            var isP256 = parameters.Curve.IsNamed && parameters.Curve.Oid.Value == P256Oid;
            if (parameters.D == null || !isP256)
            {
                key.Dispose();
                throw new InvalidOperationException($"{PrivateKeyPemKey} must be an EC P-256 private key; refusing to start.");
            }
            CryptographicOperations.ZeroMemory(parameters.D);

            return new ServiceTokenSigner(key, kid, clock);
        }

        /// <summary>A fresh token, or null when the signer is disabled.</summary>
        public string? CreateToken()
        {
            if (_key == null) return null;

            var iat = _clock.GetUtcNow().ToUnixTimeSeconds();
            var header = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["alg"] = "ES256",
                ["kid"] = Kid!,
                ["typ"] = "JWT",
            });
            var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                ["iss"] = Issuer,
                ["aud"] = Audience,
                ["svc"] = Svc,
                ["sub"] = Subject,
                ["iat"] = iat,
                ["exp"] = iat + LifetimeSeconds,
            });

            var signingInput = Base64Url(header) + "." + Base64Url(payload);
            byte[] signature;
            lock (_signLock)
            {
                // JWS ES256 uses the raw r||s form (64 bytes), not DER.
                signature = _key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            return signingInput + "." + Base64Url(signature);
        }

        private static string Base64Url(byte[] bytes)
            => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
