using KSS.Dto;
using KSS.Entity;

namespace KSS.Service.IService
{
    public interface IUserService : IBaseService<User, UserDto, UserDto, UserDto>
    {
        /// <summary>
        /// Registers a user. <paramref name="tenantCompanyId"/> is the company bound
        /// to the hostname the request arrived on, resolved SERVER-SIDE by the
        /// controller — never taken from the request body. Null means no tenant.
        /// <paramref name="clientIp"/> is the end user's address as the trusted BFF forwarded it, for the audit
        /// line and the rate limit only; null when unknown.
        /// </summary>
        Task<UserDto> RegisterAsync(RegisterRequestDto request, Guid? tenantCompanyId = null, string? clientIp = null);
        Task<AuthResponseDto> LoginAsync(LoginRequestDto request, string jwtSecret);
        Task<UserDto?> GetByUsernameAsync(string username);
        Task<UserDto?> GetByEmailAsync(string email);
        Task<UserDto?> GetByPersonIdAsync(Guid personId);

        /// <summary>
        /// Bulk lookup: for the given PersonIds, return a map PersonId → UserId
        /// for every input that has a User row. Used by dashboard report
        /// endpoints in Company and Person services.
        /// </summary>
        Task<IDictionary<Guid, Guid>> MapPersonsToUsersAsync(IEnumerable<Guid> personIds);

        // Security management — used by the /person/security page.
        Task ChangePasswordAsync(Guid userId, string currentPassword, string newPassword);

        // Administration of another user's account. Each checks, through
        // IAccountAdministrationGuard, that the caller may act on the target.
        Task AdminResetPasswordAsync(Guid callerUserId, Guid userId, string newPassword);
        Task LockAsync(Guid callerUserId, Guid userId, int lockMinutes);
        Task UnlockAsync(Guid callerUserId, Guid userId);
        Task MarkEmailVerifiedAsync(Guid callerUserId, Guid userId);
        Task MarkPhoneVerifiedAsync(Guid callerUserId, Guid userId);
        Task SetActiveAsync(Guid callerUserId, Guid userId, bool isActive);
        Task RevokeSessionsAsync(Guid callerUserId, Guid userId);

        /// <summary>
        /// Admin mistake-fix: detaches the user from its Person (PersonId = null), deactivates it and ends its
        /// sessions. No Person data changes; a later sign-up can link the same Person again. Audited.
        /// </summary>
        Task UnlinkPersonAsync(Guid callerUserId, Guid userId);

        /// <summary>The link time for GetCurrentUser: the first role assignment, or null when not linked.</summary>
        Task<DateTime?> GetLinkedAtAsync(UserDto user);
    }
}
