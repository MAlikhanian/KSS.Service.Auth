using KSS.Dto;

namespace KSS.Service.IService
{
    /// <summary>
    /// Auth's only calls into Person. Sign-up reads first (Resolve), then creates a Person on NotFound only. No call
    /// here deletes, merges or overwrites existing Person data.
    /// </summary>
    public interface IPersonApiClient
    {
        /// <summary>
        /// Read only. Sends the canonical national code and returns Person's verdict. Throws on an unknown verdict,
        /// an inconsistent PersonId, or a canonical code different from the one sent, so a contract drift can never
        /// become a write.
        /// </summary>
        Task<SignupResolveResult> ResolveForSignupAsync(string nationalId);

        /// <summary>
        /// Creates the Person for a new user, for a NotFound verdict only. When <paramref name="tenantCompanyId"/>
        /// is supplied it is sent as X-Company-Id, which makes Person's existing auto-assign create the
        /// CompanyPerson membership. Null means no tenant — no membership row, today's behaviour.
        /// </summary>
        Task<PersonDto> CreatePersonAsync(CreatePersonRequestDto request, Guid? tenantCompanyId = null);
    }
}
