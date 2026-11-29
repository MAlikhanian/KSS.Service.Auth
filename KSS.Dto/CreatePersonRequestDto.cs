namespace KSS.Dto
{
    public class CreatePersonRequestDto
    {
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
        public byte SexId { get; set; } = 1;
        // Persian language Id (fa = 12). Id 1 is Amharic — do not use.
        // English = 10 is the other active language.
        public short PreferredLanguageId { get; set; } = 12;
        public string NationalId { get; set; } = string.Empty;
        /// <summary>
        /// Null = unknown: the field is then left out of the request and Person records its own placeholder.
        /// Sign-up collects no date of birth, so it always sends null.
        /// </summary>
        public DateTime? DateOfBirth { get; set; }
        public short BirthCountryId { get; set; } = 1;
        public short BirthRegionId { get; set; } = 1;
        public int BirthCityId { get; set; } = 1;
    }
}
