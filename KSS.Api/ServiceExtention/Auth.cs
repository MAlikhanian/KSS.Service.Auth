using KSS.Dto;
using KSS.Entity;
using KSS.Repository.IRepository;
using KSS.Repository.Repository;
using KSS.Service.IService;
using KSS.Service.Service;
using Microsoft.EntityFrameworkCore;
using KSS.Data.DbContexts;

namespace KSS.Api.ServiceExtention
{
    public static class AuthServiceExtention
    {
        public static IServiceCollection AddAuthServiceExtention(this IServiceCollection services, IConfiguration configuration)
        {
            var connectionString = configuration.GetSection("ConnectionStrings")["DefaultConnection"];

            services.AddDbContext<MainDbContext>(options => options.UseSqlServer(connectionString));

            services.AddScoped<IUserRepository, UserRepository>();
            services.AddScoped<IUserService, UserService>();
            services.AddSingleton<ISignupRateLimiter, SignupRateLimiter>();

            // Role and Permission repositories and services
            services.AddScoped<IRoleRepository, RoleRepository>();
            services.AddScoped<IPermissionRepository, PermissionRepository>();
            services.AddScoped<IBaseRepository<Permission>, PermissionRepository>();
            services.AddScoped<IRoleService, RoleService>();
            services.AddScoped<IPermissionService, PermissionService>();

            // Account administration: live permission-set reads and the caller-vs-target
            // checks. Scoped so they share the request's DbContext (and its transaction).
            services.AddScoped<IPrivilegeComparer, PrivilegeComparer>();
            services.AddScoped<IAccountAdministrationGuard, AccountAdministrationGuard>();
            services.AddSingleton(new AccountAdministrationOptions());
            // PermissionController has its own dedicated read-only API; no BaseService<Permission> binding needed.

            // Register Person API client (uses APIClient helper internally)
            services.AddScoped<IPersonApiClient, PersonApiClient>();

            // The ES256 service token for Person's [ServiceOnly("auth")] routes (ServiceAuth:*). Startup.Configure
            // builds it before serving, so a bad key (or a missing one while required) refuses to start.
            services.AddSingleton(_ => ServiceTokenSigner.FromConfiguration(configuration));

            // Resolves the signup hostname to its Company from TENANT_HOSTS.
            services.AddSingleton<ITenantHostResolver, TenantHostResolver>();

            // Register Captcha service client (verifies altcha payloads against KSS.Service.Captcha)
            services.AddScoped<ICaptchaClient, CaptchaClient>();

            // Development-only captcha test mode (Captcha:DevTestMode). Startup.Configure builds it before serving,
            // so a request for it outside Development refuses to start.
            services.AddSingleton(sp => CaptchaDevTestMode.FromConfiguration(
                configuration, sp.GetRequiredService<IWebHostEnvironment>().EnvironmentName));

            return services;
        }
    }
}
