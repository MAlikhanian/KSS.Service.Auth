using AutoMapper;
using KSS.Dto;
using KSS.Entity;
using KSS.Helper;
using KSS.Repository.IRepository;
using KSS.Service.IService;
using Microsoft.Extensions.Logging;
using System.Linq.Expressions;

namespace KSS.Service.Service
{
    public class UserService : BaseService<User, UserDto, UserDto, UserDto>, IUserService
    {
        private readonly IUserRepository _userRepository;
        private readonly IPersonApiClient _personApiClient;
        private readonly IAccountAdministrationGuard _administrationGuard;
        private readonly ILogger<UserService> _logger;
        private readonly ISignupRateLimiter _signupRateLimiter;

        public UserService(IMapper mapper, IUserRepository repository, IPersonApiClient personApiClient, IAccountAdministrationGuard administrationGuard, ILogger<UserService> logger, ISignupRateLimiter signupRateLimiter) : base(mapper, repository)
        {
            _signupRateLimiter = signupRateLimiter;
            _userRepository = repository;
            _personApiClient = personApiClient;
            _administrationGuard = administrationGuard;
            _logger = logger;
        }

        /// <summary>Refusal codes sign-up returns. The text reaches the Shell, which translates it.</summary>
        public const string AlreadyRegistered = "ALREADY_REGISTERED";
        public const string SignupNeedsReview = "SIGNUP_NEEDS_REVIEW";
        public const string InvalidDateOfBirth = "INVALID_DATE_OF_BIRTH";
        public const string InvalidNationalId = "INVALID_NATIONAL_ID";
        public const string RateLimited = "RATE_LIMITED";

        public async Task<UserDto> RegisterAsync(RegisterRequestDto request, Guid? tenantCompanyId = null, string? clientIp = null)
        {
            var ip = SafeIp(clientIp);
            var canonical = NationalCode.Canonicalize(request.Username);

            // Rate limits first, per client IP and per canonical code, counting every attempt (in memory, per replica).
            var limit = _signupRateLimiter.TryAcquire(ip == "unknown" ? null : ip, canonical);
            if (limit != SignupLimit.None)
                throw Refused(RateLimited, limit == SignupLimit.PerIp ? "per-ip" : "per-code", canonical, ip);

            // 0. Inputs. The date of birth is required (model validation refuses a missing one; this keeps the service
            //    safe for any other caller). The national code is canonicalised by the SAME rule as Person (A1), so
            //    a linked account's username equals Person.NationalId.
            if (request.DateOfBirth is not DateOnly dateOfBirth)
                throw Refused(InvalidDateOfBirth, "missing", null, ip);
            if (dateOfBirth > DateOnly.FromDateTime(DateTime.UtcNow) || dateOfBirth < new DateOnly(1900, 1, 1))
                throw Refused(InvalidDateOfBirth, "out-of-range", null, ip);
            var nationalId = canonical ?? throw Refused(InvalidNationalId, "canonicalize", null, ip);

            // 1. Local duplicate checks (Auth only). An older account may hold the code un-canonicalised: check both.
            if (await _userRepository.SingleOrDefaultAsync(u => u.Username == nationalId || u.Username == request.Username) != null)
                throw Refused(AlreadyRegistered, "username", nationalId, ip);
            if (await _userRepository.SingleOrDefaultAsync(u => u.Email == request.Email) != null)
                throw Refused("DUPLICATE_EMAIL", "email", nationalId, ip);
            if (!string.IsNullOrEmpty(request.Phone)
                && await _userRepository.SingleOrDefaultAsync(u => u.Phone == request.Phone) != null)
                throw Refused("DUPLICATE_PHONE", "phone", nationalId, ip);

            // 2. Resolve against Person, read only.
            var resolved = await _personApiClient.ResolveForSignupAsync(nationalId, dateOfBirth);
            await EnsureResolutionMayLinkAsync(resolved, ip);

            // 3. One transaction, committed LAST (A4): a failure anywhere below leaves no Auth user, so a retry is
            //    never refused as "already registered". A Person created below survives a failure with the entered
            //    date of birth, so the retry's Resolve returns Match and links it: never a second Person.
            await using var transaction = await _userRepository.BeginRegistrationTransactionAsync();

            // Id, CreatedBy, CreatedAt are set by ApplyEntityDefaults. On the link branch the PersonId is set at
            // insert (A5); on NotFound the user stays unlinked and inactive until its Person exists.
            var linkNow = resolved.Result is SignupResolution.Match or SignupResolution.MatchPlaceholderDob;
            var user = new User
            {
                PersonId = linkNow ? resolved.PersonId : null,
                Username = nationalId,
                Email = request.Email,
                Phone = request.Phone,
                CountryId = request.CountryId,
                PasswordHash = Authentication.PasswordHash(request.Password),
                IsActive = linkNow,
                IsEmailVerified = false,
                IsPhoneVerified = false,
                FailedLoginAttempts = 0
            };

            await _userRepository.AddAsync(user);

            var resolution = resolved.Result;
            var personId = resolved.PersonId;
            var personCreated = false;

            if (!linkNow)
            {
                // 4. NotFound: the only Person insert, with the ENTERED date of birth.
                (personId, personCreated, resolution) = await CreateOrResolveAgainAsync(request, nationalId, dateOfBirth, tenantCompanyId, ip);
            }

            try
            {
                // 5. Link, assign the default "User" role (all permissions except Admin), activate. 6. Commit.
                if (!linkNow)
                {
                    user.PersonId = personId;
                    user.IsActive = true;
                    _userRepository.Update(user, false);
                }
                // Explicit on both branches: the user row's persistence never depends on the role step saving.
                await _userRepository.SaveChangesAsync();
                await _userRepository.AssignDefaultRoleAsync(user.Id);
                await transaction.CommitAsync();
            }
            catch (Exception ex)
            {
                if (personCreated)
                {
                    // The Person keeps the entered date of birth; the retry's Resolve links it. Id only, no PII.
                    _logger.LogError("Signup left an unlinked Person {PersonId}: {Type}", personId, ex.GetType().Name);
                }
                throw;
            }

            var fill = resolution == SignupResolution.MatchPlaceholderDob;
            _logger.LogInformation(
                "SignupLinkAudit action=link user={UserId} person={PersonId} result={Resolution} fill={Fill} ip={Ip} nationalId={Masked}",
                user.Id, personId, resolution, fill, ip, NationalCode.Mask(nationalId));

            // 7. After the commit (A3): fill a placeholder date of birth. A failure never fails the sign-up: the
            //    account is already linked, and the fill is idempotent on Person's side.
            if (fill)
                await FillPlaceholderAfterLinkAsync(personId!.Value, dateOfBirth, user.Id);

            return _mapper.Map<UserDto>(user);
        }

        /// <summary>Refuses a verdict that must create nothing, and a Person that another user already holds.</summary>
        private async Task EnsureResolutionMayLinkAsync(SignupResolveResult resolved, string ip)
        {
            switch (resolved.Result)
            {
                case SignupResolution.Mismatch:
                    throw Refused(SignupNeedsReview, "mismatch", resolved.NationalId, ip);
                case SignupResolution.Ambiguous:
                    throw Refused(SignupNeedsReview, "ambiguous", resolved.NationalId, ip);
                case SignupResolution.Match:
                case SignupResolution.MatchPlaceholderDob:
                    var personId = resolved.PersonId!.Value;
                    if (await _userRepository.CountAsync(u => u.PersonId == personId) > 0)
                        throw Refused(AlreadyRegistered, "person-held", resolved.NationalId, ip);
                    return;
                case SignupResolution.NotFound:
                    return;
                default:
                    throw new InvalidOperationException("Unhandled sign-up resolution");
            }
        }

        /// <summary>
        /// The NotFound branch: create the Person. If Person refuses it as a duplicate (a parallel sign-up created it
        /// after our Resolve), Resolve once more and follow that answer (A2). DUPLICATE_NATIONAL_ID never reaches a
        /// sign-up user.
        /// </summary>
        private async Task<(Guid? PersonId, bool Created, SignupResolution Resolution)> CreateOrResolveAgainAsync(
            RegisterRequestDto request, string nationalId, DateOnly dateOfBirth, Guid? tenantCompanyId, string ip)
        {
            // Leave SexId / Birth*Id at DTO defaults — the user fills them in from the profile page.
            // PreferredLanguageId defaults to 12 (Persian). The date of birth is ALWAYS the entered one.
            var createPersonRequest = new CreatePersonRequestDto
            {
                FirstName = request.FirstName,
                LastName = request.LastName,
                NationalId = nationalId,
                BirthCountryId = request.CountryId ?? 1,
                DateOfBirth = dateOfBirth.ToDateTime(TimeOnly.MinValue),
            };

            try
            {
                // Tenant membership: on a tenant's hostname the company travels as X-Company-Id and Person's
                // auto-assign creates the CompanyPerson row. Unknown host => null => no membership. Unchanged.
                var created = await _personApiClient.CreatePersonAsync(createPersonRequest, tenantCompanyId);
                return (created.Id, true, SignupResolution.NotFound);
            }
            catch (BusinessRuleException ex) when (ex.Message == "DUPLICATE_NATIONAL_ID")
            {
                var again = await _personApiClient.ResolveForSignupAsync(nationalId, dateOfBirth);
                if (again.Result == SignupResolution.NotFound)
                    throw Refused(SignupNeedsReview, "create-duplicate", nationalId, ip);
                await EnsureResolutionMayLinkAsync(again, ip);
                return (again.PersonId, false, again.Result);
            }
        }

        private async Task FillPlaceholderAfterLinkAsync(Guid personId, DateOnly dateOfBirth, Guid userId)
        {
            try
            {
                var result = await _personApiClient.FillPlaceholderDobAsync(personId, dateOfBirth, userId);
                if (result is "Filled" or "AlreadyFilled")
                    _logger.LogInformation("SignupLinkAudit action=fill user={UserId} person={PersonId} result={Result}", userId, personId, result);
                else
                    _logger.LogWarning("SignupLinkAudit action=fill user={UserId} person={PersonId} result={Result}", userId, personId,
                        result == "NotPlaceholder" ? result : "unexpected");
            }
            catch (Exception ex)
            {
                _logger.LogWarning("SignupLinkAudit action=fill-failed user={UserId} person={PersonId} type={Type}", userId, personId, ex.GetType().Name);
            }
        }

        /// <summary>
        /// Logs one refused-signup line and returns the exception to throw. The line carries the code, a fixed
        /// detail word, the client IP and the MASKED national code only: never a full code, name, e-mail or phone.
        /// </summary>
        private BusinessRuleException Refused(string code, string detail, string? nationalId, string ip)
        {
            _logger.LogWarning("SignupLinkAudit action=refused code={Code} detail={Detail} ip={Ip} nationalId={Masked}",
                code, detail, ip, NationalCode.Mask(nationalId));
            return new BusinessRuleException(code);
        }

        /// <summary>An IP for a log line: a parsed address, or "unknown". Never raw header text.</summary>
        private static string SafeIp(string? clientIp)
            => System.Net.IPAddress.TryParse(clientIp?.Trim(), out var address) ? address.ToString() : "unknown";

        public async Task<AuthResponseDto> LoginAsync(LoginRequestDto request, string jwtSecret)
        {
            // Find user by username
            var user = await _userRepository.SingleOrDefaultAsync(u => u.Username == request.Username);
            if (user == null)
            {
                throw new UnauthorizedAccessException("Invalid username or password");
            }

            // Check if account is locked
            if (user.LockedUntil.HasValue && user.LockedUntil.Value > DateTime.UtcNow)
            {
                throw new UnauthorizedAccessException($"Account is locked until {user.LockedUntil.Value:yyyy-MM-dd HH:mm:ss}");
            }

            // Check if account is active
            if (!user.IsActive)
            {
                throw new UnauthorizedAccessException("Account is inactive");
            }

            // Verify password
            if (!Authentication.PasswordVerify(user.PasswordHash, request.Password))
            {
                // Increment failed login attempts
                user.FailedLoginAttempts++;
                
                // Lock account after 5 failed attempts for 30 minutes
                if (user.FailedLoginAttempts >= 5)
                {
                    user.LockedUntil = DateTime.UtcNow.AddMinutes(30);
                }

                _userRepository.Update(user);
                await _userRepository.SaveChangesAsync();

                throw new UnauthorizedAccessException("Invalid username or password");
            }

            // Reset failed login attempts on successful login
            user.FailedLoginAttempts = 0;
            user.LockedUntil = null;
            user.LastLoginAt = DateTime.UtcNow;

            // Generate refresh token
            var refreshToken = Guid.NewGuid().ToString() + Guid.NewGuid().ToString();
            user.RefreshToken = refreshToken;
            user.RefreshTokenExpires = DateTime.UtcNow.AddDays(7); // 7 days expiry

            _userRepository.Update(user);
            await _userRepository.SaveChangesAsync();

            // Load user roles and permissions for JWT claims
            var roles = await _userRepository.GetUserRolesAsync(user.Id);
            var roleIds = await _userRepository.GetUserRoleIdsAsync(user.Id);
            var permissions = await _userRepository.GetUserPermissionsAsync(user.Id);

            // Generate JWT token with roles, role Ids, permissions, and PersonId.
            // RoleIds power the Person service's RoleAccess lookups.
            var token = Authentication.JwtTokenGenerate(jwtSecret, user.Username, roles, permissions, user.PersonId, roleIds, 180);

            return new AuthResponseDto
            {
                Token = token,
                RefreshToken = refreshToken,
                TokenExpires = DateTime.UtcNow.AddMinutes(180),
                User = _mapper.Map<UserDto>(user),
                Roles = roles,
                Permissions = permissions
            };
        }

        public async Task<UserDto?> GetByUsernameAsync(string username)
        {
            var user = await _userRepository.SingleOrDefaultAsync(u => u.Username == username);
            return user != null ? _mapper.Map<UserDto>(user) : null;
        }

        public async Task<UserDto?> GetByEmailAsync(string email)
        {
            var user = await _userRepository.SingleOrDefaultAsync(u => u.Email == email);
            return user != null ? _mapper.Map<UserDto>(user) : null;
        }

        public async Task<UserDto?> GetByPersonIdAsync(Guid personId)
        {
            var user = await _userRepository.SingleOrDefaultAsync(u => u.PersonId == personId);
            return user != null ? _mapper.Map<UserDto>(user) : null;
        }

        public async Task<IDictionary<Guid, Guid>> MapPersonsToUsersAsync(IEnumerable<Guid> personIds)
        {
            // Materialize input once; tolerate duplicates and Guid.Empty.
            var ids = personIds?
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToList() ?? new List<Guid>();
            if (ids.Count == 0)
                return new Dictionary<Guid, Guid>();

            var users = await _userRepository.ToListAsync(u => u.PersonId.HasValue && ids.Contains(u.PersonId.Value));
            return users.ToDictionary(u => u.PersonId!.Value, u => u.Id);
        }

        // ─── Security management (powers the /person/security page) ───

        public async Task ChangePasswordAsync(Guid userId, string currentPassword, string newPassword)
        {
            ValidatePassword(newPassword);

            var user = await _userRepository.SingleOrDefaultAsync(u => u.Id == userId)
                       ?? throw new BusinessRuleException("User not found");

            if (!Authentication.PasswordVerify(user.PasswordHash, currentPassword))
                throw new BusinessRuleException("Current password is incorrect");

            user.PasswordHash = Authentication.PasswordHash(newPassword);
            user.PasswordResetToken = null;
            user.PasswordResetExpires = null;
            _userRepository.Update(user);
            await _userRepository.SaveChangesAsync();
        }

        public async Task AdminResetPasswordAsync(Guid callerUserId, Guid userId, string newPassword)
        {
            await _administrationGuard.EnsureMayActOnAsync(callerUserId, userId, AdminOperation.AdminResetPassword);
            ValidatePassword(newPassword);

            var user = await _userRepository.SingleOrDefaultAsync(u => u.Id == userId)
                       ?? throw new BusinessRuleException("User not found");

            user.PasswordHash = Authentication.PasswordHash(newPassword);
            user.PasswordResetToken = null;
            user.PasswordResetExpires = null;
            _userRepository.Update(user);
            await _userRepository.SaveChangesAsync();
        }

        public async Task LockAsync(Guid callerUserId, Guid userId, int lockMinutes)
        {
            await _administrationGuard.EnsureMayActOnAsync(callerUserId, userId, AdminOperation.Lock);
            if (lockMinutes <= 0)
                throw new BusinessRuleException("Lock duration must be positive");

            var user = await _userRepository.SingleOrDefaultAsync(u => u.Id == userId)
                       ?? throw new BusinessRuleException("User not found");

            user.LockedUntil = DateTime.UtcNow.AddMinutes(lockMinutes);
            _userRepository.Update(user);
            await _userRepository.SaveChangesAsync();
        }

        public async Task UnlockAsync(Guid callerUserId, Guid userId)
        {
            await _administrationGuard.EnsureMayActOnAsync(callerUserId, userId, AdminOperation.Unlock);
            var user = await _userRepository.SingleOrDefaultAsync(u => u.Id == userId)
                       ?? throw new BusinessRuleException("User not found");

            user.LockedUntil = null;
            user.FailedLoginAttempts = 0;
            _userRepository.Update(user);
            await _userRepository.SaveChangesAsync();
        }

        public async Task MarkEmailVerifiedAsync(Guid callerUserId, Guid userId)
        {
            await _administrationGuard.EnsureMayActOnAsync(callerUserId, userId, AdminOperation.MarkEmailVerified);
            var user = await _userRepository.SingleOrDefaultAsync(u => u.Id == userId)
                       ?? throw new BusinessRuleException("User not found");

            user.IsEmailVerified = true;
            user.EmailVerifiedAt = DateTime.UtcNow;
            _userRepository.Update(user);
            await _userRepository.SaveChangesAsync();
        }

        public async Task MarkPhoneVerifiedAsync(Guid callerUserId, Guid userId)
        {
            await _administrationGuard.EnsureMayActOnAsync(callerUserId, userId, AdminOperation.MarkPhoneVerified);
            var user = await _userRepository.SingleOrDefaultAsync(u => u.Id == userId)
                       ?? throw new BusinessRuleException("User not found");

            user.IsPhoneVerified = true;
            user.PhoneVerifiedAt = DateTime.UtcNow;
            _userRepository.Update(user);
            await _userRepository.SaveChangesAsync();
        }

        public async Task SetActiveAsync(Guid callerUserId, Guid userId, bool isActive)
        {
            await _administrationGuard.EnsureMayActOnAsync(callerUserId, userId, AdminOperation.SetActive);
            if (!isActive)
                await _administrationGuard.EnsureMayDeactivateAsync(userId);
            var user = await _userRepository.SingleOrDefaultAsync(u => u.Id == userId)
                       ?? throw new BusinessRuleException("User not found");

            user.IsActive = isActive;
            _userRepository.Update(user);
            await _userRepository.SaveChangesAsync();
        }

        public async Task UnlinkPersonAsync(Guid callerUserId, Guid userId)
        {
            await _administrationGuard.EnsureMayActOnAsync(callerUserId, userId, AdminOperation.UnlinkPerson);
            await _administrationGuard.EnsureMayDeactivateAsync(userId);
            var user = await _userRepository.SingleOrDefaultAsync(u => u.Id == userId)
                       ?? throw new BusinessRuleException("User not found");
            if (user.PersonId is not Guid personId)
                throw new BusinessRuleException("NOT_LINKED");

            user.PersonId = null;
            user.IsActive = false;
            user.RefreshToken = null;
            user.RefreshTokenExpires = null;
            _userRepository.Update(user);
            await _userRepository.SaveChangesAsync();

            _logger.LogInformation("SignupLinkAudit action=unlink actor={ActorId} user={UserId} person={PersonId} at={At:O}",
                callerUserId, userId, personId, DateTime.UtcNow);
        }

        public async Task<DateTime?> GetLinkedAtAsync(UserDto user)
            => user.PersonId == null ? null : await _userRepository.GetFirstRoleAssignedAtAsync(user.Id);

        public async Task RevokeSessionsAsync(Guid callerUserId, Guid userId)
        {
            await _administrationGuard.EnsureMayActOnAsync(callerUserId, userId, AdminOperation.RevokeSessions);
            var user = await _userRepository.SingleOrDefaultAsync(u => u.Id == userId)
                       ?? throw new BusinessRuleException("User not found");

            user.RefreshToken = null;
            user.RefreshTokenExpires = null;
            _userRepository.Update(user);
            await _userRepository.SaveChangesAsync();
        }

        private static void ValidatePassword(string password)
        {
            if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
                throw new BusinessRuleException("Password must be at least 8 characters");
        }
    }
}
