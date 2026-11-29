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
        /// <summary>Exactly one Person holds the code (by its canonical form or a leading-zero variant).</summary>
        Match,
        /// <summary>More than one Person holds the code.</summary>
        Ambiguous
    }

    /// <summary>Body of Person's ResolveForSignup.</summary>
    public class SignupResolveRequestDto
    {
        public string NationalId { get; set; } = string.Empty;
    }

    /// <summary>Person's ResolveForSignup answer as received on the wire.</summary>
    public class SignupResolveResponseDto
    {
        public string Result { get; set; } = string.Empty;
        public Guid? PersonId { get; set; }

        /// <summary>The canonical national code, as Person computed it.</summary>
        public string NationalId { get; set; } = string.Empty;
    }

    /// <summary>A validated resolve answer: PersonId is set exactly when the result is Match.</summary>
    public sealed record SignupResolveResult(SignupResolution Result, Guid? PersonId, string NationalId);
}
