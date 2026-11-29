namespace KSS.Dto
{
    public class UserDto
    {
        public Guid Id { get; set; }
        public Guid? PersonId { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string? Phone { get; set; }
        public short? CountryId { get; set; }
        public bool IsEmailVerified { get; set; }
        public DateTime? EmailVerifiedAt { get; set; }
        public bool IsPhoneVerified { get; set; }
        public DateTime? PhoneVerifiedAt { get; set; }
        public DateTime? LastLoginAt { get; set; }
        public int FailedLoginAttempts { get; set; }
        public DateTime? LockedUntil { get; set; }
        public DateTime? PasswordResetExpires { get; set; }
        public DateTime? RefreshTokenExpires { get; set; }
        public Guid CreatedBy { get; set; }
        public DateTime CreatedAt { get; set; }
        public Guid? UpdatedBy { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public Guid? DeletedBy { get; set; }
        public DateTime? DeletedAt { get; set; }
        public bool IsActive { get; set; }

        /// <summary>
        /// When this account was linked to its Person: the time its first role was assigned, written in the same
        /// transaction as the link. Filled only by GetCurrentUser; null when the account holds no Person.
        /// </summary>
        public DateTime? LinkedAt { get; set; }
    }
}
