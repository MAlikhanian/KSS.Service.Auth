using System.Net;
using System.Text;
using KSS.Service.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KSS.Api.Tests
{
    /// <summary>
    /// Captcha:DevTestMode: in Development only, the one known test payload verifies without the captcha service;
    /// any other payload is verified normally. Requested anywhere else (or malformed), the service refuses to start.
    /// </summary>
    public class CaptchaDevTestModeTests
    {
        private static IConfiguration Config(string? devTestMode, string? environment = null)
        {
            var values = new Dictionary<string, string?>
            {
                ["TokenSetting:JwtSecret"] = "dummy-test-only-" + new string('x', 48),
                ["Authentication:Type"] = "JwtBearer",
                ["PORT"] = "0",
            };
            if (devTestMode != null) values[CaptchaDevTestMode.ConfigKey] = devTestMode;
            if (environment != null) values["ASPNETCORE_ENVIRONMENT"] = environment;
            return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        }

        // ── the decision ─────────────────────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("Production")]
        [InlineData("Staging")]
        [InlineData("Test")]
        [InlineData("")]
        [InlineData(null)]
        public void Requested_outside_Development_throws(string? environment)
        {
            var ex = Assert.Throws<InvalidOperationException>(() => CaptchaDevTestMode.FromConfiguration(Config("true"), environment));
            Assert.Contains("refusing to start", ex.Message);
        }

        [Theory]
        [InlineData("yes")]
        [InlineData("1")]
        [InlineData("on")]
        public void A_malformed_flag_throws_even_in_Development(string value)
            => Assert.Throws<InvalidOperationException>(() => CaptchaDevTestMode.FromConfiguration(Config(value), "Development"));

        [Theory]
        [InlineData("Development")]
        [InlineData("development")]          // the same comparison as IsDevelopment()
        public void Requested_in_Development_is_active(string environment)
            => Assert.True(CaptchaDevTestMode.FromConfiguration(Config("true"), environment).Active);

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("false")]
        [InlineData("False")]
        public void Off_by_default_and_when_false_in_every_environment(string? value)
        {
            Assert.False(CaptchaDevTestMode.FromConfiguration(Config(value), "Production").Active);
            Assert.False(CaptchaDevTestMode.FromConfiguration(Config(value), "Development").Active);
        }

        // ── the service refuses to start ─────────────────────────────────────────────────────────────────────────

        private sealed class TestEnv(string name) : IWebHostEnvironment
        {
            public string EnvironmentName { get; set; } = name;
            public string ApplicationName { get; set; } = "KSS.Api";
            public string WebRootPath { get; set; } = AppContext.BaseDirectory;
            public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
            public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }

        /// <summary>An IServer that never listens, so the real host runs its whole startup without binding a port.</summary>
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

        /// <summary>
        /// The real generic host with the real Startup (ConfigureServices + Configure). Kestrel is replaced by a server
        /// that never listens. In-memory configuration only: no appsettings file is read.
        /// </summary>
        private sealed class ListLoggerProvider : ILoggerProvider
        {
            public List<(LogLevel Level, string Text)> Entries { get; } = new();
            public ILogger CreateLogger(string categoryName) => new ListLogger(this);
            public void Dispose() { }
            private sealed class ListLogger(ListLoggerProvider owner) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (owner.Entries) owner.Entries.Add((logLevel, formatter(state, exception)));
                }
            }
        }

        private static async Task<NoListenServer> StartRealHost(string? devTestMode, string environment, ListLoggerProvider? logs = null)
        {
            var server = new NoListenServer();
            var values = new Dictionary<string, string?>
            {
                ["TokenSetting:JwtSecret"] = "dummy-test-only-" + new string('x', 48),
                ["Authentication:Type"] = "JwtBearer",
                ["PORT"] = "0",
            };
            if (devTestMode != null) values[CaptchaDevTestMode.ConfigKey] = devTestMode;
            using var host = new HostBuilder()
                .UseEnvironment(environment)
                .ConfigureAppConfiguration(c => c.AddInMemoryCollection(values))
                .ConfigureLogging(l => { l.ClearProviders(); if (logs != null) l.AddProvider(logs); })
                .ConfigureWebHost(w => w
                    .UseKestrel()
                    .UseStartup<Startup>()
                    .ConfigureServices(sc => sc.AddSingleton<Microsoft.AspNetCore.Hosting.Server.IServer>(server)))
                .Build();
            try
            {
                await host.StartAsync();
            }
            finally
            {
                if (server.Started) await host.StopAsync();
            }
            return server;
        }

        [Theory]
        [InlineData("Production")]
        [InlineData("Staging")]
        public async Task The_real_host_refuses_to_start_with_the_flag_on_outside_Development_before_the_server_starts(string environment)
        {
            NoListenServer? started = null;
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => started = await StartRealHost("true", environment));
            Assert.Contains("refusing to start", ex.Message);
            Assert.Contains(CaptchaDevTestMode.ConfigKey, ex.Message);
            Assert.Null(started);
        }

        [Fact]
        public async Task The_real_host_refuses_to_start_on_a_malformed_flag()
            => await Assert.ThrowsAsync<InvalidOperationException>(() => StartRealHost("yes", "Development"));

        [Theory]
        [InlineData(null, "Production")]          // today's Prod: flag absent
        [InlineData("false", "Production")]
        [InlineData("true", "Development")]       // the test mode where it is allowed
        public async Task Control_the_real_host_starts_where_the_flag_is_allowed(string? flag, string environment)
            => Assert.True((await StartRealHost(flag, environment)).Started);

        [Fact]
        public async Task The_test_mode_announces_itself_loudly_at_startup_and_only_when_on()
        {
            var on = new ListLoggerProvider();
            await StartRealHost("true", "Development", on);
            Assert.Single(on.Entries, e => e.Level == LogLevel.Warning && e.Text.StartsWith("CAPTCHA DEV TEST MODE IS ON"));

            var off = new ListLoggerProvider();
            await StartRealHost(null, "Development", off);
            Assert.DoesNotContain(off.Entries, e => e.Text.Contains("CAPTCHA DEV TEST MODE"));
        }

        // ── the verdict ──────────────────────────────────────────────────────────────────────────────────────────

        private sealed class CountingHandler(bool valid) : HttpMessageHandler
        {
            public int Calls { get; private set; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(valid ? "{\"valid\":true}" : "{\"valid\":false}", Encoding.UTF8, "application/json"),
                });
            }
        }

        private static (CaptchaClient Client, CountingHandler Handler) Client(bool active, bool serviceSaysValid = false)
        {
            var handler = new CountingHandler(serviceSaysValid);
            var mode = active ? CaptchaDevTestMode.FromConfiguration(Config("true"), "Development") : CaptchaDevTestMode.Off;
            return (new CaptchaClient(handler, new Uri("http://captcha.test/"), NullLogger<CaptchaClient>.Instance, mode), handler);
        }

        [Fact]
        public async Task Test_mode_accepts_the_known_payload_without_calling_the_captcha_service()
        {
            var (client, handler) = Client(active: true);
            Assert.True(await client.VerifyAsync(CaptchaDevTestMode.TestPayload));
            Assert.Equal(0, handler.Calls);
        }

        [Theory]
        [InlineData("altcha-dev-test ")]
        [InlineData("ALTCHA-DEV-TEST")]
        [InlineData("not-the-test-payload")]
        public async Task Test_mode_sends_any_other_payload_to_normal_verification(string payload)
        {
            var (client, handler) = Client(active: true, serviceSaysValid: false);
            Assert.False(await client.VerifyAsync(payload));
            Assert.Equal(1, handler.Calls);
        }

        [Fact]
        public async Task Control_with_the_mode_off_the_known_payload_is_just_another_payload()
        {
            var (client, handler) = Client(active: false, serviceSaysValid: false);
            Assert.False(await client.VerifyAsync(CaptchaDevTestMode.TestPayload));
            Assert.Equal(1, handler.Calls);
        }

        [Fact]
        public void The_container_resolves_the_mode_through_the_environment_check()
        {
            // The DI registration uses the same check: resolving it in Production with the flag on throws.
            var config = Config("true");
            var services = new ServiceCollection();
            var env = new TestEnv("Production");
            services.AddSingleton<IConfiguration>(config);
            services.AddSingleton<IWebHostEnvironment>(env);
            services.AddLogging();
            new Startup(config).ConfigureServices(services);
            using var sp = services.BuildServiceProvider();
            Assert.Throws<InvalidOperationException>(() => sp.GetRequiredService<CaptchaDevTestMode>());
        }
    }
}
