namespace KSS.Dto
{
    /// <summary>
    /// What Person reports about a national code before any sign-up write. The names are the exact strings
    /// Person emits; an unknown string is refused, never guessed.
    /// </summary>
    public enum SignupResolution
    {
        /// <summary>No Person holds the code: the only case in which sign-up creates a Person.</summary>
        NotFound,
        /// <summary>One Person holds the code and its real date of birth equals the one supplied.</summary>
        Match,
        /// <summary>One Person holds the code and its stored date of birth is the unknown placeholder.</summary>
        MatchPlaceholderDob,
        /// <summary>One Person holds the code and its date of birth differs.</summary>
        Mismatch,
        /// <summary>More than one Person matches the code.</summary>
        Ambiguous
    }

    /// <summary>Body of Person's ResolveForSignup.</summary>
    public class SignupResolveRequestDto
    {
        public string NationalId { get; set; } = string.Empty;

        /// <summary>yyyy-MM-dd.</summary>
        public string DateOfBirth { get; set; } = string.Empty;
    }

    /// <summary>Person's ResolveForSignup answer as received on the wire.</summary>
    public class SignupResolveResponseDto
    {
        public string Result { get; set; } = string.Empty;
        public Guid? PersonId { get; set; }

        /// <summary>The canonical national code, as Person computed it.</summary>
        public string NationalId { get; set; } = string.Empty;
    }

    /// <summary>A validated resolve answer: PersonId is set exactly when the result names one Person.</summary>
    public sealed record SignupResolveResult(SignupResolution Result, Guid? PersonId, string NationalId);

    /// <summary>Body of Person's FillPlaceholderDob: replaces a placeholder date of birth with the entered one.</summary>
    public class FillPlaceholderDobRequestDto
    {
        public Guid PersonId { get; set; }

        /// <summary>yyyy-MM-dd.</summary>
        public string DateOfBirth { get; set; } = string.Empty;

        /// <summary>The Auth user just linked to the Person; Person writes it in its log line.</summary>
        public Guid UserId { get; set; }
    }

    /// <summary>FillPlaceholderDob's answer. Each of the three means the call is done.</summary>
    public class FillPlaceholderDobResponseDto
    {
        /// <summary>Filled, AlreadyFilled or NotPlaceholder.</summary>
        public string Result { get; set; } = string.Empty;
    }
}
