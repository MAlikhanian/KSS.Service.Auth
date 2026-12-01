using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KSS.Dto;
using KSS.Helper;
using KSS.Service.Service;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace KSS.Api.Tests
{
    /// <summary>
    /// Auth's side of the service token (Person contract §5/§6). Every token is checked by an independent oracle
    /// configured exactly as Person verifies: ES256 only, kid -> public key, iss/aud exact, 30 s skew, lifetime at
    /// most 300 s. Keys are throwaway pairs made in test memory; no key material is written anywhere.
    /// </summary>
    public class ServiceTokenTests
    {
        // ── keys and configuration ───────────────────────────────────────────────────────────────────────────────

        private const string Kid = "test-1";

        private static ECDsa NewP256() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

        private static IConfiguration Config(string? pem, string? kid = Kid, string? required = null)
        {
            var values = new Dictionary<string, string?>();
            if (pem != null) values[ServiceTokenSigner.PrivateKeyPemKey] = pem;
            if (kid != null) values[ServiceTokenSigner.KidKey] = kid;
            if (required != null) values[ServiceTokenSigner.RequiredKey] = required;
            return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        }

        private sealed class ManualClock : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
            public override DateTimeOffset GetUtcNow() => Now;
        }

        // ── the oracle: Person's checks, independently configured ────────────────────────────────────────────────

        private static async Task<(bool Valid, string Why)> PersonWouldAccept(string token, IReadOnlyDictionary<string, ECDsa> publicKeys)
        {
            var parameters = new TokenValidationParameters
            {
                ValidAlgorithms = new[] { SecurityAlgorithms.EcdsaSha256 },
                ValidIssuer = "auth-service",
                ValidAudience = "person-signup",
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ClockSkew = TimeSpan.FromSeconds(30),
                IssuerSigningKeyResolver = (_, _, kid, _) =>
                    kid != null && publicKeys.TryGetValue(kid, out var k) ? new[] { new ECDsaSecurityKey(k) { KeyId = kid } } : Array.Empty<SecurityKey>(),
            };
            var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, parameters);
            if (!result.IsValid) return (false, result.Exception?.GetType().Name ?? "invalid");
            var jwt = (JsonWebToken)result.SecurityToken;
            if (jwt.Alg != "ES256") return (false, "alg");
            if (!jwt.TryGetPayloadValue<long>("iat", out var iat) || !jwt.TryGetPayloadValue<long>("exp", out var exp)) return (false, "no-iat-exp");
            if (exp - iat > 300) return (false, "lifetime");
            if (!jwt.TryGetPayloadValue<string>("svc", out var svc) || svc != "auth") return (false, "svc");
            return (true, "ok");
        }

        private static ECDsa PublicOf(ECDsa key)
        {
            var pub = ECDsa.Create();
            pub.ImportSubjectPublicKeyInfo(key.ExportSubjectPublicKeyInfo(), out _);
            return pub;
        }

        // ── the format ───────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task A_signed_token_is_accepted_by_Persons_checks_and_has_exactly_the_frozen_shape()
        {
            using var key = NewP256();
            var clock = new ManualClock();
            var signer = ServiceTokenSigner.FromConfiguration(Config(key.ExportPkcs8PrivateKeyPem()), clock);

            var token = signer.CreateToken()!;

            var (valid, why) = await PersonWouldAccept(token, new Dictionary<string, ECDsa> { [Kid] = PublicOf(key) });
            Assert.True(valid, why);

            var parts = token.Split('.');
            Assert.Equal(3, parts.Length);
            using var header = JsonDocument.Parse(Base64UrlDecode(parts[0]));
            using var payload = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            Assert.Equal(new[] { "alg", "kid", "typ" }, header.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n));
            Assert.Equal("ES256", header.RootElement.GetProperty("alg").GetString());
            Assert.Equal(Kid, header.RootElement.GetProperty("kid").GetString());
            Assert.Equal(new[] { "aud", "exp", "iat", "iss", "sub", "svc" }, payload.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n));
            Assert.Equal("auth-service", payload.RootElement.GetProperty("iss").GetString());
            Assert.Equal("person-signup", payload.RootElement.GetProperty("aud").GetString());
            Assert.Equal("auth", payload.RootElement.GetProperty("svc").GetString());
            Assert.Equal("auth-service", payload.RootElement.GetProperty("sub").GetString());
            var iat = payload.RootElement.GetProperty("iat").GetInt64();
            Assert.Equal(clock.Now.ToUnixTimeSeconds(), iat);
            Assert.Equal(iat + 300, payload.RootElement.GetProperty("exp").GetInt64());
            Assert.Equal(64, Base64UrlDecode(parts[2]).Length);       // raw r||s, not DER
        }

        [Fact]
        public void Every_call_gets_a_fresh_token()
        {
            using var key = NewP256();
            var clock = new ManualClock();
            var signer = ServiceTokenSigner.FromConfiguration(Config(key.ExportPkcs8PrivateKeyPem()), clock);

            var first = signer.CreateToken()!;
            clock.Now = clock.Now.AddSeconds(7);
            var second = signer.CreateToken()!;

            Assert.NotEqual(first, second);
            using var p1 = JsonDocument.Parse(Base64UrlDecode(first.Split('.')[1]));
            using var p2 = JsonDocument.Parse(Base64UrlDecode(second.Split('.')[1]));
            Assert.Equal(7, p2.RootElement.GetProperty("iat").GetInt64() - p1.RootElement.GetProperty("iat").GetInt64());
        }

        [Fact]
        public async Task An_expired_token_is_refused_by_the_oracle_so_freshness_matters()
        {
            using var key = NewP256();
            var clock = new ManualClock { Now = DateTimeOffset.UtcNow.AddSeconds(-400) };   // signed 400 s ago
            var token = ServiceTokenSigner.FromConfiguration(Config(key.ExportPkcs8PrivateKeyPem()), clock).CreateToken()!;
            Assert.False((await PersonWouldAccept(token, new Dictionary<string, ECDsa> { [Kid] = PublicOf(key) })).Valid);
        }

        // ── revert controls: the oracle does refuse what Person refuses ──────────────────────────────────────────

        [Fact]
        public async Task Control_the_oracle_refuses_an_unknown_kid_another_key_HS256_and_a_wrong_audience()
        {
            using var key = NewP256();
            using var other = NewP256();
            var token = ServiceTokenSigner.FromConfiguration(Config(key.ExportPkcs8PrivateKeyPem())).CreateToken()!;

            Assert.False((await PersonWouldAccept(token, new Dictionary<string, ECDsa> { ["test-2"] = PublicOf(key) })).Valid);   // unknown kid
            Assert.False((await PersonWouldAccept(token, new Dictionary<string, ECDsa> { [Kid] = PublicOf(other) })).Valid);     // wrong key

            var hs = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "auth-service", Audience = "person-signup",
                Claims = new Dictionary<string, object> { ["svc"] = "auth", ["sub"] = "auth-service" },
                SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)) { KeyId = Kid }, SecurityAlgorithms.HmacSha256),
            });
            Assert.False((await PersonWouldAccept(hs, new Dictionary<string, ECDsa> { [Kid] = PublicOf(key) })).Valid);          // HS256

            var wrongAud = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "auth-service", Audience = "someone-else",
                Claims = new Dictionary<string, object> { ["svc"] = "auth" },
                SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(key) { KeyId = Kid }, SecurityAlgorithms.EcdsaSha256),
            });
            Assert.False((await PersonWouldAccept(wrongAud, new Dictionary<string, ECDsa> { [Kid] = PublicOf(key) })).Valid);    // wrong aud
        }

        [Fact]
        public async Task Rotation_both_kids_configured_accept_either_signer()
        {
            using var oldKey = NewP256();
            using var newKey = NewP256();
            var keys = new Dictionary<string, ECDsa> { ["auth-old"] = PublicOf(oldKey), ["auth-new"] = PublicOf(newKey) };
            var oldToken = ServiceTokenSigner.FromConfiguration(Config(oldKey.ExportPkcs8PrivateKeyPem(), "auth-old")).CreateToken()!;
            var newToken = ServiceTokenSigner.FromConfiguration(Config(newKey.ExportPkcs8PrivateKeyPem(), "auth-new")).CreateToken()!;

            Assert.True((await PersonWouldAccept(oldToken, keys)).Valid);
            Assert.True((await PersonWouldAccept(newToken, keys)).Valid);
            keys.Remove("auth-old");
            Assert.False((await PersonWouldAccept(oldToken, keys)).Valid);   // old kid dropped after the window
        }

        // ── configuration: fail closed ───────────────────────────────────────────────────────────────────────────

        private static string PemBlock(string label, string body) => "-----BEGIN " + label + "-----\n" + body + "\n-----END " + label + "-----";

        public static IEnumerable<object[]> BadKeys()
        {
            using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            using var rsa = RSA.Create(2048);
            using var p256 = NewP256();
            yield return new object[] { "not PEM at all", "just some text" };
            yield return new object[] { "PEM with garbage body", PemBlock("PRIVATE KEY", "bm90LWEta2V5") };
            yield return new object[] { "P-384 key", p384.ExportPkcs8PrivateKeyPem() };
            yield return new object[] { "RSA key", rsa.ExportPkcs8PrivateKeyPem() };
            yield return new object[] { "public key only", p256.ExportSubjectPublicKeyInfoPem() };
        }

        [Theory]
        [MemberData(nameof(BadKeys))]
        public void A_bad_key_throws_and_the_message_never_carries_key_material(string label, string pem)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => ServiceTokenSigner.FromConfiguration(Config(pem)));
            Assert.Contains("refusing to start", ex.Message);
            var bodyLine = pem.Split('\n').FirstOrDefault(l => l.Length > 20 && !l.StartsWith("-----"));
            if (bodyLine != null) Assert.DoesNotContain(bodyLine, ex.Message);
            Assert.NotNull(label);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public void A_key_without_a_kid_throws(string? kid)
        {
            using var key = NewP256();
            Assert.Throws<InvalidOperationException>(() => ServiceTokenSigner.FromConfiguration(Config(key.ExportPkcs8PrivateKeyPem(), kid)));
        }

        [Fact]
        public void No_key_is_disabled_and_makes_no_token_unless_required()
        {
            var signer = ServiceTokenSigner.FromConfiguration(Config(null, null));
            Assert.False(signer.Enabled);
            Assert.Null(signer.CreateToken());
            Assert.False(ServiceTokenSigner.FromConfiguration(Config(null, null, "false")).Enabled);
            Assert.Throws<InvalidOperationException>(() => ServiceTokenSigner.FromConfiguration(Config(null, null, "true")));
            Assert.Throws<InvalidOperationException>(() => ServiceTokenSigner.FromConfiguration(Config(null, null, "yes")));   // malformed flag
        }

        [Fact]
        public void Control_a_good_key_with_required_true_is_enabled()
        {
            using var key = NewP256();
            var signer = ServiceTokenSigner.FromConfiguration(Config(key.ExportPkcs8PrivateKeyPem(), required: "true"));
            Assert.True(signer.Enabled);
            Assert.Equal(Kid, signer.Kid);
        }

        // ── the service refuses to start (real host, no port bound) ──────────────────────────────────────────────

        private sealed class NoListenServer : Microsoft.AspNetCore.Hosting.Server.IServer
        {
            public Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
            public bool Started { get; private set; }
            public Task StartAsync<TContext>(Microsoft.AspNetCore.Hosting.Server.IHttpApplication<TContext> application, CancellationToken ct) where TContext : notnull
            {
                Started = true;
                return Task.CompletedTask;
            }
            public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
            public void Dispose() { }
        }

        private sealed class ListLoggerProvider : ILoggerProvider
        {
            public List<string> Lines { get; } = new();
            public ILogger CreateLogger(string categoryName) => new ListLogger(this);
            public void Dispose() { }
            private sealed class ListLogger(ListLoggerProvider owner) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (owner.Lines) owner.Lines.Add(formatter(state, exception) + (exception == null ? "" : " | " + exception));
                }
            }
        }

        private static async Task<bool> StartRealHost(Dictionary<string, string?> serviceAuth, ListLoggerProvider? logs = null)
        {
            var server = new NoListenServer();
            var values = new Dictionary<string, string?>
            {
                ["TokenSetting:JwtSecret"] = "dummy-test-only-" + new string('x', 48),
                ["Authentication:Type"] = "JwtBearer",
                ["PORT"] = "0",
            };
            foreach (var kv in serviceAuth) values[kv.Key] = kv.Value;
            using var host = new HostBuilder()
                .UseEnvironment("Production")
                .ConfigureAppConfiguration(c => c.AddInMemoryCollection(values))
                .ConfigureLogging(l => { l.ClearProviders(); if (logs != null) l.AddProvider(logs); })
                .ConfigureWebHost(w => w.UseKestrel().UseStartup<Startup>()
                    .ConfigureServices(sc => sc.AddSingleton<Microsoft.AspNetCore.Hosting.Server.IServer>(server)))
                .Build();
            try { await host.StartAsync(); }
            finally { if (server.Started) await host.StopAsync(); }
            return server.Started;
        }

        [Fact]
        public async Task The_real_host_refuses_to_start_on_a_bad_key_or_a_missing_required_key()
        {
            using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            using var good = NewP256();
            await Assert.ThrowsAsync<InvalidOperationException>(() => StartRealHost(new() { [ServiceTokenSigner.PrivateKeyPemKey] = p384.ExportPkcs8PrivateKeyPem(), [ServiceTokenSigner.KidKey] = Kid }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => StartRealHost(new() { [ServiceTokenSigner.PrivateKeyPemKey] = good.ExportPkcs8PrivateKeyPem() }));   // no kid
            await Assert.ThrowsAsync<InvalidOperationException>(() => StartRealHost(new() { [ServiceTokenSigner.RequiredKey] = "true" }));
        }

        [Fact]
        public async Task Control_the_real_host_starts_without_a_key_with_one_warning_and_with_a_good_key_logging_only_the_kid()
        {
            var none = new ListLoggerProvider();
            Assert.True(await StartRealHost(new(), none));
            Assert.Single(none.Lines, l => l.StartsWith("Service token not configured"));

            using var good = NewP256();
            var pem = good.ExportPkcs8PrivateKeyPem();
            var with = new ListLoggerProvider();
            Assert.True(await StartRealHost(new() { [ServiceTokenSigner.PrivateKeyPemKey] = pem, [ServiceTokenSigner.KidKey] = "auth-20261201", [ServiceTokenSigner.RequiredKey] = "true" }, with));
            Assert.Contains(with.Lines, l => l == "Service token configured: kid=auth-20261201");
            var keyBody = pem.Split('\n')[1];
            Assert.DoesNotContain(with.Lines, l => l.Contains(keyBody) || l.Contains("PRIVATE KEY"));
        }

        // ── which calls carry it ─────────────────────────────────────────────────────────────────────────────────

        private sealed class RecordingHandler : HttpMessageHandler
        {
            public List<(string Path, string? Authorization, string? Company)> Seen { get; } = new();
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var path = request.RequestUri!.AbsolutePath;
                Seen.Add((path, request.Headers.Authorization?.ToString(),
                    request.Headers.TryGetValues("X-Company-Id", out var c) ? c.Single() : null));
                var body = path.EndsWith("ResolveForSignup")
                    ? "{\"result\":\"NotFound\",\"personId\":null,\"nationalId\":\"code-x\"}"
                    : "{\"id\":\"" + Guid.CreateVersion7() + "\",\"nationalId\":\"code-x\"}";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }
        }

        [Fact]
        public async Task Resolve_and_create_carry_a_fresh_valid_bearer_token_and_create_keeps_the_tenant_header()
        {
            using var key = NewP256();
            var signer = ServiceTokenSigner.FromConfiguration(Config(key.ExportPkcs8PrivateKeyPem()));
            var handler = new RecordingHandler();
            var client = new PersonApiClient(new APIClient(handler, "http://person.test/"), signer);
            var company = Guid.CreateVersion7();

            await client.ResolveForSignupAsync("code-x");
            await client.CreatePersonAsync(new CreatePersonRequestDto { NationalId = "code-x", FirstName = "F", LastName = "L" }, company);

            Assert.Equal(new[] { "/Api/Person/ResolveForSignup", "/Api/Person/AddWithTranslation" }, handler.Seen.Select(s => s.Path));
            var keys = new Dictionary<string, ECDsa> { [Kid] = PublicOf(key) };
            foreach (var (_, authorization, _) in handler.Seen)
            {
                Assert.StartsWith("Bearer ", authorization);
                var (valid, why) = await PersonWouldAccept(authorization!["Bearer ".Length..], keys);
                Assert.True(valid, why);
            }
            Assert.Null(handler.Seen[0].Company);
            Assert.Equal(company.ToString(), handler.Seen[1].Company);
        }

        [Fact]
        public async Task Control_without_a_key_no_Authorization_header_is_sent()
        {
            var handler = new RecordingHandler();
            var client = new PersonApiClient(new APIClient(handler, "http://person.test/"), ServiceTokenSigner.FromConfiguration(Config(null, null)));

            await client.ResolveForSignupAsync("code-x");
            await client.CreatePersonAsync(new CreatePersonRequestDto { NationalId = "code-x" });

            Assert.All(handler.Seen, s => Assert.Null(s.Authorization));
        }

        [Fact]
        public void The_client_has_no_route_to_the_locked_fill()
            => Assert.DoesNotContain(typeof(KSS.Service.IService.IPersonApiClient).GetMethods(), m => m.Name.Contains("Fill"));

        private static byte[] Base64UrlDecode(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
    }
}
