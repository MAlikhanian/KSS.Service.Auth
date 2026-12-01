using KSS.Dto;
using KSS.Helper;
using KSS.Service.IService;
using Microsoft.Extensions.Configuration;

namespace KSS.Service.Service
{
    public class PersonApiClient : IPersonApiClient
    {
        private readonly APIClient _apiClient;
        private readonly ServiceTokenSigner _serviceToken;

        public PersonApiClient(IConfiguration configuration, ServiceTokenSigner serviceToken)
        {
            var personApiUrl = configuration["PersonApi:BaseUrl"]
                ?? configuration["PersonApi__BaseUrl"]
                ?? "http://localhost:5055";

            _apiClient = new APIClient(personApiUrl);
            _serviceToken = serviceToken;
        }

        /// <summary>For tests: the transport is supplied.</summary>
        public PersonApiClient(APIClient apiClient, ServiceTokenSigner serviceToken)
        {
            _apiClient = apiClient;
            _serviceToken = serviceToken;
        }

        /// <summary>
        /// Headers for Person's [ServiceOnly("auth")] routes: a FRESH service token per call, when the signer is
        /// configured. Without a key no Authorization header is sent (harmless while Person's check is dormant).
        /// </summary>
        private Dictionary<string, string> ServiceHeaders()
        {
            var headers = new Dictionary<string, string>();
            var token = _serviceToken.CreateToken();
            if (token != null) headers["Authorization"] = "Bearer " + token;
            return headers;
        }

        public async Task<PersonDto> CreatePersonAsync(CreatePersonRequestDto request, Guid? tenantCompanyId = null)
        {
            // Person's CreatePersonWithTranslationDto expects names inside a
            // Translations array, not flat fields. The signup form collects a
            // single first/last name pair — write it under the caller's
            // preferred language so the name renders in that locale, and let
            // the user fill the other language from the profile page.
            var payload = BuildCreatePayload(request);

            try
            {
                // Person's PersonService assigns the new person to X-Company-Id when
                // present. Sent ONLY here, and only for a host Auth itself resolved.
                var headers = ServiceHeaders();
                if (tenantCompanyId is Guid companyId)
                    headers["X-Company-Id"] = companyId.ToString();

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

        /// <summary>
        /// The AddWithTranslation body. camelCase keys are written out (a dictionary's keys are not renamed by the JSON
        /// policy). An unknown date of birth is LEFT OUT, never sent as a default date: Person records its own
        /// placeholder.
        /// </summary>
        public static Dictionary<string, object?> BuildCreatePayload(CreatePersonRequestDto request)
        {
            var payload = new Dictionary<string, object?>
            {
                ["sexId"] = request.SexId,
                ["preferredLanguageId"] = request.PreferredLanguageId,
                ["nationalId"] = request.NationalId,
                ["birthCountryId"] = request.BirthCountryId,
                ["birthRegionId"] = request.BirthRegionId,
                ["birthCityId"] = request.BirthCityId,
                ["translations"] = new[]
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
            if (request.DateOfBirth is DateTime dateOfBirth)
                payload["dateOfBirth"] = dateOfBirth.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            return payload;
        }

        public async Task<SignupResolveResult> ResolveForSignupAsync(string nationalId)
        {
            var body = new SignupResolveRequestDto { NationalId = nationalId };

            SignupResolveResponseDto response;
            try
            {
                response = await _apiClient.Post<SignupResolveResponseDto, SignupResolveRequestDto>("Api/Person/ResolveForSignup", body, ServiceHeaders());
            }
            catch (UpstreamApiException ex) when (ex.Status >= 400 && ex.Status < 500)
            {
                throw new BusinessRuleException(ex.Message);
            }

            return Validate(response, nationalId);
        }

        /// <summary>
        /// Turns the wire answer into a verdict, or throws. Only the exact result names are accepted (no numbers, no
        /// case folding, no retired names); PersonId must be present exactly for Match; and Person's canonical code
        /// must equal the one Auth sent, so the two services never disagree on the key.
        /// </summary>
        public static SignupResolveResult Validate(SignupResolveResponseDto? response, string sentCanonicalNationalId)
        {
            if (response == null)
                throw new InvalidOperationException("Person ResolveForSignup returned no body");

            if (!Enum.GetNames<SignupResolution>().Contains(response.Result, StringComparer.Ordinal))
                throw new InvalidOperationException("Person ResolveForSignup returned an unknown result");

            var result = Enum.Parse<SignupResolution>(response.Result);
            var namesOnePerson = result == SignupResolution.Match;
            var hasPerson = response.PersonId is Guid id && id != Guid.Empty;
            if (namesOnePerson != hasPerson)
                throw new InvalidOperationException("Person ResolveForSignup returned a PersonId inconsistent with its result");

            if (!string.Equals(response.NationalId, sentCanonicalNationalId, StringComparison.Ordinal))
                throw new InvalidOperationException("Person ResolveForSignup canonicalised the national code differently");

            return new SignupResolveResult(result, namesOnePerson ? response.PersonId : null, response.NationalId);
        }
    }
}
