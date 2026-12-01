using Microsoft.Extensions.Configuration;

namespace KSS.Service.Service
{
    /// <summary>
    /// Development-only captcha test mode, for integration tests. When active, the one known test payload
    /// <see cref="TestPayload"/> verifies without calling the captcha service; every other payload is verified
    /// normally. It is configured by Captcha:DevTestMode (env Captcha__DevTestMode), default off.
    ///
    /// Fail-closed: requested outside the Development environment, or set to anything but true/false, it throws.
    /// Startup builds it before serving, so such a configuration refuses to start rather than being ignored.
    /// </summary>
    public sealed class CaptchaDevTestMode
    {
        public const string ConfigKey = "Captcha:DevTestMode";

        /// <summary>
        /// The known test payload. Not a secret: it is honoured only where this mode may be active (Development).
        /// </summary>
        public const string TestPayload = "altcha-dev-test";

        public const string AllowedEnvironment = "Development";

        /// <summary>True only when requested AND the environment is Development.</summary>
        public bool Active { get; }

        private CaptchaDevTestMode(bool active) => Active = active;

        /// <summary>The mode for a test or a caller that never wants it.</summary>
        public static CaptchaDevTestMode Off { get; } = new(false);

        /// <summary>
        /// Reads the flag and checks it against the environment. Throws when the flag is malformed, or when it is
        /// on in any environment other than exactly Development (Production, Staging, unset, anything else).
        /// </summary>
        public static CaptchaDevTestMode FromConfiguration(IConfiguration configuration, string? environmentName)
        {
            var raw = configuration[ConfigKey];
            if (string.IsNullOrWhiteSpace(raw))
                return Off;
            if (!bool.TryParse(raw.Trim(), out var requested))
                throw new InvalidOperationException($"{ConfigKey} must be true or false; refusing to start.");
            if (!requested)
                return Off;
            // The same comparison as IHostEnvironment.IsDevelopment().
            if (!string.Equals(environmentName, AllowedEnvironment, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"{ConfigKey} is on outside the {AllowedEnvironment} environment; refusing to start.");
            return new CaptchaDevTestMode(true);
        }
    }
}
