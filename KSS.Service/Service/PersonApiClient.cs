using System.Globalization;
using KSS.Dto;
using KSS.Helper;
using KSS.Service.IService;
using Microsoft.Extensions.Configuration;

namespace KSS.Service.Service
{
    public class PersonApiClient : IPersonApiClient
    {
        private readonly APIClient _apiClient;

        public PersonApiClient(IConfiguration configuration)
        {
            var personApiUrl = configuration["PersonApi:BaseUrl"]
                ?? configuration["PersonApi__BaseUrl"]
                ?? "http://localhost:5055";

            _apiClient = new APIClient(personApiUrl);
        }

        public async Task<PersonDto> CreatePersonAsync(CreatePersonRequestDto request, Guid? tenantCompanyId = null)
        {
            // Person's CreatePersonWithTranslationDto expects names inside a
            // Translations array, not flat fields. The signup form collects a
            // single first/last name pair — write it under the caller's
            // preferred language so the name renders in that locale, and let
            // the user fill the other language from the profile page.
            var payload = new
            {
                request.SexId,
                request.PreferredLanguageId,
                request.NationalId,
                request.DateOfBirth,
                request.BirthCountryId,
                request.BirthRegionId,
                request.BirthCityId,
                Translations = new[]
                {
                    new
                    {
                        LanguageId = request.PreferredLanguageId,
                        request.FirstName,
                        request.LastName,
                        FatherName = (string?)null,
                    },
                },
            };

            try
            {
                // Person's PersonService assigns the new person to X-Company-Id when
                // present. Sent ONLY here, and only for a host Auth itself resolved.
                var headers = tenantCompanyId is Guid companyId
                    ? new Dictionary<string, string> { ["X-Company-Id"] = companyId.ToString() }
                    : null;

                return await _apiClient.Post<PersonDto, object>("Api/Person/AddWithTranslation", payload, headers);
            }
            catch (UpstreamApiException ex) when (ex.Status >= 400 && ex.Status < 500)
            {
                // Person returned a domain error (e.g. DUPLICATE_NATIONAL_ID).
                // Re-throw as BusinessRuleException so UserController turns it
                // into the same clean 400 + code the rest of signup uses.
                throw new BusinessRuleException(ex.Message);
            }
        }

        public async Task<SignupResolveResult> ResolveForSignupAsync(string nationalId, DateOnly dateOfBirth)
        {
            var body = new SignupResolveRequestDto
            {
                NationalId = nationalId,
                DateOfBirth = dateOfBirth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            };

            SignupResolveResponseDto response;
            try
            {
                response = await _apiClient.Post<SignupResolveResponseDto, SignupResolveRequestDto>("Api/Person/ResolveForSignup", body);
            }
            catch (UpstreamApiException ex) when (ex.Status >= 400 && ex.Status < 500)
            {
                throw new BusinessRuleException(ex.Message);
            }

            return Validate(response, nationalId);
        }

        /// <summary>
        /// Turns the wire answer into a verdict, or throws. Only the exact result names are accepted (no numbers, no
        /// case folding); PersonId must be present exactly for the two verdicts that name one Person; and Person's
        /// canonical code must equal the one Auth sent, so the two services never disagree on the key.
        /// </summary>
        public static SignupResolveResult Validate(SignupResolveResponseDto? response, string sentCanonicalNationalId)
        {
            if (response == null)
                throw new InvalidOperationException("Person ResolveForSignup returned no body");

            if (!Enum.GetNames<SignupResolution>().Contains(response.Result, StringComparer.Ordinal))
                throw new InvalidOperationException("Person ResolveForSignup returned an unknown result");

            var result = Enum.Parse<SignupResolution>(response.Result);
            var namesOnePerson = result is SignupResolution.Match or SignupResolution.MatchPlaceholderDob;
            var hasPerson = response.PersonId is Guid id && id != Guid.Empty;
            if (namesOnePerson != hasPerson)
                throw new InvalidOperationException("Person ResolveForSignup returned a PersonId inconsistent with its result");

            if (!string.Equals(response.NationalId, sentCanonicalNationalId, StringComparison.Ordinal))
                throw new InvalidOperationException("Person ResolveForSignup canonicalised the national code differently");

            return new SignupResolveResult(result, namesOnePerson ? response.PersonId : null, response.NationalId);
        }

        public async Task<string> FillPlaceholderDobAsync(Guid personId, DateOnly dateOfBirth, Guid userId)
        {
            var body = new FillPlaceholderDobRequestDto
            {
                PersonId = personId,
                DateOfBirth = dateOfBirth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                UserId = userId,
            };

            var response = await _apiClient.Post<FillPlaceholderDobResponseDto, FillPlaceholderDobRequestDto>("Api/Person/FillPlaceholderDob", body);
            return response?.Result ?? string.Empty;
        }
    }
}
