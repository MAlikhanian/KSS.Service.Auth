using System.ComponentModel.DataAnnotations;

namespace KSS.Dto
{
    public class RegisterRequestDto
    {
        [Required]
        [MaxLength(50)]
        public string Username { get; set; } = string.Empty;

        [Required]
        [EmailAddress]
        [MaxLength(128)]
        public string Email { get; set; } = string.Empty;

        [Required]
        [MinLength(6)]
        public string Password { get; set; } = string.Empty;

        [Required]
        [MaxLength(50)]
        public string FirstName { get; set; } = string.Empty;

        [Required]
        [MaxLength(50)]
        public string LastName { get; set; } = string.Empty;

        [MaxLength(15)]
        public string? Phone { get; set; }

        public short? CountryId { get; set; }

        /// <summary>
        /// Required, yyyy-MM-dd. Sign-up uses it to resolve the national code against an existing Person and
        /// stores it on a Person it creates; a sign-up never falls back to a default date.
        /// </summary>
        [Required]
        public DateOnly? DateOfBirth { get; set; }
    }
}
