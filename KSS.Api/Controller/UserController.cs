using System.Security.Claims;
using KSS.Api.Authorization;
using KSS.Dto;
using KSS.Helper;
using KSS.Helper.CustomAttribute;
using KSS.Service.IService;
using KSS.Service.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace KSS.Api.Controller
{
    [ApiController]
    [Route("Api/[controller]/[action]")]
    [ServiceFilter(typeof(RequireExplicitAuthorizationFilter))]
    public class UserController : ControllerBase
    {
        private const string CaptchaHeaderName = "X-Captcha-Payload";

        /// <summary>
        /// Hostname the signup was served from, set by the Shell BFF from the real
        /// request Host. Used only to look the host up in Auth's own TENANT_HOSTS
        /// config — an unknown or forged value resolves to null and simply yields no
        /// company membership, never a fallback to some default tenant.
        /// </summary>
        private const string TenantHostHeaderName = "X-Tenant-Host";

        /// <summary>
        /// The end user's address, set by the Shell BFF on its internal call (Auth otherwise sees the BFF pod). Used
        /// for the sign-up audit line and the per-IP limit only, and parsed as an address or ignored. Without it the
        /// connection's remote address is used.
        /// </summary>
        private const string ClientIpHeaderName = "X-Client-Ip";

        private readonly IUserService _userService;
        private readonly IRoleService _roleService;
        private readonly ICaptchaClient _captchaClient;
        private readonly IConfiguration _configuration;
        private readonly ITenantHostResolver _tenantHostResolver;

        public UserController(IUserService userService, IRoleService roleService, ICaptchaClient captchaClient, IConfiguration configuration, ITenantHostResolver tenantHostResolver)
        {
            _userService = userService;
            _roleService = roleService;
            _captchaClient = captchaClient;
            _configuration = configuration;
            _tenantHostResolver = tenantHostResolver;
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<ActionResult<UserDto>> Register([FromBody] RegisterRequestDto request)
        {
            if (!await VerifyCaptchaAsync())
                return BadRequest(new { message = "Captcha verification failed." });

            try
            {
                // Resolve the tenant SERVER-SIDE. The company is never read from the
                // request body: Register is [AllowAnonymous], so a caller-supplied
                // company id would let anyone register into any tenant.
                var tenantHost = Request.Headers.TryGetValue(TenantHostHeaderName, out var hostValue)
                    ? hostValue.ToString()
                    : null;
                var tenantCompanyId = _tenantHostResolver.ResolveCompanyId(tenantHost);

                var clientIp = Request.Headers.TryGetValue(ClientIpHeaderName, out var ipValue)
                    ? ipValue.ToString()
                    : HttpContext.Connection.RemoteIpAddress?.ToString();

                var user = await _userService.RegisterAsync(request, tenantCompanyId, clientIp);
                return Ok(user);
            }
            catch (BusinessRuleException ex) when (ex.Message == UserService.RateLimited)
            {
                return StatusCode(429, new { message = ex.Message });
            }
            catch (BusinessRuleException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "An error occurred during registration", error = ex.Message });
            }
        }

        [HttpPost]
        [AllowAnonymous]
        public async Task<ActionResult<AuthResponseDto>> Login([FromBody] LoginRequestDto request)
        {
            if (!await VerifyCaptchaAsync())
                return BadRequest(new { message = "Captcha verification failed." });

            try
            {
                var jwtSecret = _configuration["JWT_SECRET"]
                    ?? _configuration["TokenSetting:JwtSecret"]
                    ?? _configuration["TokenSetting__JwtSecret"];

                if (string.IsNullOrEmpty(jwtSecret))
                {
                    return StatusCode(500, new { message = "JWT Secret is not configured" });
                }

                var authResponse = await _userService.LoginAsync(request, jwtSecret);
                return Ok(authResponse);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Unauthorized(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "An error occurred during login", error = ex.Message });
            }
        }

        private async Task<bool> VerifyCaptchaAsync()
        {
            if (!Request.Headers.TryGetValue(CaptchaHeaderName, out var values))
                return false;
            return await _captchaClient.VerifyAsync(values.ToString());
        }

        [HttpGet]
        [Authorize]
        [CallerScoped]
        public async Task<ActionResult<UserDto>> GetCurrentUser()
        {
            try
            {
                var username = User.Identity?.Name;
                if (string.IsNullOrEmpty(username))
                {
                    return Unauthorized(new { message = "User not authenticated" });
                }

                var user = await _userService.GetByUsernameAsync(username);
                if (user == null)
                {
                    return NotFound(new { message = "User not found" });
                }

                user.LinkedAt = await _userService.GetLinkedAtAsync(user);
                return Ok(user);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "An error occurred", error = ex.Message });
            }
        }

        // ─── Security management (powers the /person/security page) ───

        /// <summary>GET /Api/User/ByPersonId/{personId} — returns the User row tied to a PersonId, or 404.</summary>
        [HttpGet("{personId}")]
        [HasPermission("Person.Security.Read")]
        public async Task<ActionResult<UserDto>> ByPersonId(Guid personId)
        {
            var user = await _userService.GetByPersonIdAsync(personId);
            if (user == null) return NotFound(new { message = "No user account linked to this person" });
            return Ok(user);
        }

        /// <summary>
        /// POST /Api/User/MapPersonsToUsers — bulk version of ByPersonId. Body:
        /// { personIds: [...] }. Returns a map of PersonId → UserId (only inputs
        /// that have a User row appear in the response). Powers dashboard report
        /// endpoints in Company and Person services. Requires authentication;
        /// available to any logged-in user (no specific permission).
        /// </summary>
        [HttpPost]
        [Authorize]
        [AuthenticatedOnly("Resolves caller-supplied person ids to user ids; returns no account detail.")]
        public async Task<ActionResult<IDictionary<Guid, Guid>>> MapPersonsToUsers([FromBody] PersonsToUsersRequestDto dto)
        {
            var map = await _userService.MapPersonsToUsersAsync(dto?.PersonIds ?? new List<Guid>());
            return Ok(map);
        }

        /// <summary>PUT /Api/User/ChangePassword — self-service password change.</summary>
        [HttpPut]
        [Authorize]
        [CallerScoped]
        public async Task<ActionResult> ChangePassword([FromBody] ChangePasswordDto dto)
        {
            var callerUserId = GetCallerUserId();
            if (callerUserId == null) return Unauthorized();
            await _userService.ChangePasswordAsync(callerUserId.Value, dto.CurrentPassword, dto.NewPassword);
            return NoContent();
        }

        /// <summary>PUT /Api/User/AdminResetPassword — admin override, no current password required.</summary>
        [HttpPut]
        [HasPermission("Person.Security.Modify")]
        public async Task<ActionResult> AdminResetPassword([FromBody] AdminResetPasswordDto dto)
        {
            var callerUserId = GetCallerUserId();
            if (callerUserId == null) return Unauthorized();
            await _userService.AdminResetPasswordAsync(callerUserId.Value, dto.UserId, dto.NewPassword);
            return NoContent();
        }

        /// <summary>POST /Api/User/Lock/{userId} — admin lock for N minutes.</summary>
        [HttpPost("{userId}")]
        [HasPermission("Person.Security.Modify")]
        public async Task<ActionResult> Lock(Guid userId, [FromBody] LockUserDto dto)
        {
            var callerUserId = GetCallerUserId();
            if (callerUserId == null) return Unauthorized();
            await _userService.LockAsync(callerUserId.Value, userId, dto.LockMinutes);
            return NoContent();
        }

        /// <summary>POST /Api/User/Unlock/{userId} — clear lock + reset failed attempts.</summary>
        [HttpPost("{userId}")]
        [HasPermission("Person.Security.Modify")]
        public async Task<ActionResult> Unlock(Guid userId)
        {
            var callerUserId = GetCallerUserId();
            if (callerUserId == null) return Unauthorized();
            await _userService.UnlockAsync(callerUserId.Value, userId);
            return NoContent();
        }

        /// <summary>POST /Api/User/MarkEmailVerified/{userId} — admin mark email verified.</summary>
        [HttpPost("{userId}")]
        [HasPermission("Person.Security.Modify")]
        public async Task<ActionResult> MarkEmailVerified(Guid userId)
        {
            var callerUserId = GetCallerUserId();
            if (callerUserId == null) return Unauthorized();
            await _userService.MarkEmailVerifiedAsync(callerUserId.Value, userId);
            return NoContent();
        }

        /// <summary>POST /Api/User/MarkPhoneVerified/{userId} — admin mark phone verified.</summary>
        [HttpPost("{userId}")]
        [HasPermission("Person.Security.Modify")]
        public async Task<ActionResult> MarkPhoneVerified(Guid userId)
        {
            var callerUserId = GetCallerUserId();
            if (callerUserId == null) return Unauthorized();
            await _userService.MarkPhoneVerifiedAsync(callerUserId.Value, userId);
            return NoContent();
        }

        /// <summary>PUT /Api/User/SetActive/{userId} — admin toggle IsActive.</summary>
        [HttpPut("{userId}")]
        [HasPermission("Person.Security.Modify")]
        public async Task<ActionResult> SetActive(Guid userId, [FromBody] SetActiveDto dto)
        {
            var callerUserId = GetCallerUserId();
            if (callerUserId == null) return Unauthorized();
            await _userService.SetActiveAsync(callerUserId.Value, userId, dto.IsActive);
            return NoContent();
        }

        /// <summary>
        /// POST /Api/User/UnlinkPerson/{userId} — admin mistake-fix: detach the account from its Person and
        /// deactivate it. Guarded like every account-administration operation (never on one's own account); no
        /// Person data changes. Audited by a SignupLinkAudit line.
        /// </summary>
        [HttpPost("{userId}")]
        [HasPermission("Person.Security.Modify")]
        public async Task<ActionResult> UnlinkPerson(Guid userId)
        {
            var callerUserId = GetCallerUserId();
            if (callerUserId == null) return Unauthorized();
            try
            {
                await _userService.UnlinkPersonAsync(callerUserId.Value, userId);
            }
            catch (BusinessRuleException ex)
            {
                return BadRequest(new { message = ex.Message });
            }
            return NoContent();
        }

        /// <summary>POST /Api/User/RevokeSessions/{userId} — clear refresh token (forces logout).</summary>
        [HttpPost("{userId}")]
        [HasPermission("Person.Security.Modify")]
        public async Task<ActionResult> RevokeSessions(Guid userId)
        {
            var callerUserId = GetCallerUserId();
            if (callerUserId == null) return Unauthorized();
            await _userService.RevokeSessionsAsync(callerUserId.Value, userId);
            return NoContent();
        }

        /// <summary>GET /Api/User/UserRoles/{userId} — list roles assigned to the user.</summary>
        [HttpGet("{userId}")]
        [HasPermission("Person.Security.Read")]
        public async Task<ActionResult<List<string>>> UserRoles(Guid userId)
        {
            var roles = await _roleService.GetUserRoleNamesAsync(userId);
            return Ok(roles);
        }

        /// <summary>PUT /Api/User/AssignRoles — replace role assignments for a user.</summary>
        [HttpPut]
        [HasPermission("Person.Security.Modify")]
        public async Task<ActionResult> AssignRoles([FromBody] AssignRoleRequestDto request)
        {
            var callerUserId = GetCallerUserId();
            if (callerUserId == null) return Unauthorized();
            await _roleService.AssignRolesToUserAsync(callerUserId.Value, request);
            return NoContent();
        }

        // Resolve the caller's userId from the JWT. Falls back to looking up by username
        // since the existing JWT claim set uses "name" for username, "personId" for PersonId,
        // but no explicit userId claim.
        private Guid? GetCallerUserId()
        {
            var raw = User.FindFirstValue("userId");
            if (Guid.TryParse(raw, out var id)) return id;

            var username = User.Identity?.Name;
            if (string.IsNullOrEmpty(username)) return null;
            var user = _userService.SingleOrDefault(u => u.Username == username);
            return user?.Id;
        }
    }
}
