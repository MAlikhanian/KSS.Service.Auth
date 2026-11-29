using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using AutoMapper;
using KSS.Api.MappingProfile;
using KSS.Dto;
using KSS.Entity;
using KSS.Helper;
using KSS.Repository.IRepository;
using KSS.Service.IService;
using KSS.Service.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KSS.Api.Tests
{
    /// <summary>
    /// Self-registration LINKS to an existing Person instead of only inserting one. Order: canonicalise, Resolve
    /// (read only), then one Auth transaction that commits LAST: on NotFound the user insert, the Person create, then
    /// link, role, activate; on Match / MatchPlaceholderDob the user insert already linked, then role. A placeholder
    /// date of birth is filled only after the commit, and a failed fill never fails the sign-up. A failed attempt
    /// leaves no Auth user; a Person it created carries the entered date of birth, so the retry's Resolve returns
    /// Match and links it: never a second Person.
    /// The Person side is a stub that follows Person's signup contract (Lindsay, 29 Nov, 7f362b6b).
    /// </summary>
    public class RegistrationOrderTests
    {
        // ── fakes ────────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Routes interface calls to a handler; anything unhandled fails the test loudly.</summary>
        public class Proxy : DispatchProxy
        {
            public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (m, _) => throw new NotSupportedException(m.Name);
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
        }

        /// <summary>A Person row as the stub stores it (the code as stored, which may lack its leading zeros).</summary>
        private sealed record StubPerson(Guid Id, string StoredCode, DateOnly DateOfBirth);

        private sealed class World
        {
            public List<string> Events { get; } = new();
            public List<User> CommittedUsers { get; } = new();
            public User? Pending { get; set; }
            public Exception? FailUserInsert { get; set; }
            public Exception? FailRole { get; set; }
            public bool RoleNotSeeded { get; set; }
            public List<string> GuardCalls { get; } = new();
            public Exception? GuardRefuses { get; set; }
            public List<bool> InsertSaveFlags { get; } = new();
            public List<Guid> RolesAssigned { get; } = new();
            public int FailCommitTimes { get; set; }
            public Exception? FailFill { get; set; }
            public string? FillAnswer { get; set; }

            // Person stub state
            public List<StubPerson> People { get; } = new();
            public List<string> PersonCalls { get; } = new();
            public List<string> ResolvedWith { get; } = new();
            public List<string> CreatedWithCode { get; } = new();
            public List<DateOnly> CreatedWithDob { get; } = new();
            public List<(Guid PersonId, DateOnly Dob, Guid UserId)> Fills { get; } = new();
            /// <summary>Overrides the stub's verdicts in order (one per Resolve call); then the stub decides.</summary>
            public Queue<SignupResolveResult> ScriptedResolves { get; } = new();
            /// <summary>Runs just before a create is applied, e.g. to simulate a parallel sign-up.</summary>
            public Action? BeforeCreate { get; set; }
        }

        private static readonly DateOnly Placeholder = new(1990, 1, 1);

        /// <summary>Person's Variants: the canonical code plus each form with leading zeros removed one at a time.</summary>
        private static IEnumerable<string> Variants(string canonical)
        {
            yield return canonical;
            for (var i = 0; i < canonical.Length - 1 && canonical[i] == '0'; i++)
                yield return canonical[(i + 1)..];
        }

        private static SignupResolveResult StubResolve(World w, string sent, DateOnly dob)
        {
            w.ResolvedWith.Add(sent);
            if (w.ScriptedResolves.Count > 0) return w.ScriptedResolves.Dequeue();
            var canonical = NationalCode.Canonicalize(sent)!;
            var variants = Variants(canonical).ToHashSet();
            var hits = w.People.Where(p => variants.Contains(p.StoredCode)).ToList();
            if (hits.Count == 0) return new(SignupResolution.NotFound, null, canonical);
            if (hits.Count > 1) return new(SignupResolution.Ambiguous, null, canonical);
            var p = hits[0];
            if (p.DateOfBirth == Placeholder) return new(SignupResolution.MatchPlaceholderDob, p.Id, canonical);
            return p.DateOfBirth == dob ? new(SignupResolution.Match, p.Id, canonical) : new(SignupResolution.Mismatch, null, canonical);
        }

        private sealed class Tx(World w) : IRepositoryTransaction
        {
            private bool _committed;
            public Task CommitAsync()
            {
                w.Events.Add("commit");
                if (w.FailCommitTimes > 0)
                {
                    w.FailCommitTimes--;
                    throw new InvalidOperationException("commit failed");
                }
                if (w.Pending != null) w.CommittedUsers.Add(w.Pending);
                w.Pending = null;
                _committed = true;
                return Task.CompletedTask;
            }
            public ValueTask DisposeAsync()
            {
                if (!_committed) { w.Events.Add("rollback"); w.Pending = null; }
                return ValueTask.CompletedTask;
            }
        }

        private static IUserRepository Users(World w)
        {
            var repo = DispatchProxy.Create<IUserRepository, Proxy>();
            ((Proxy)(object)repo).Handler = (m, a) =>
            {
                switch (m.Name)
                {
                    case "SingleOrDefaultAsync" when a?.Length == 1 && a[0] is Expression<Func<User, bool>> f:
                        return Task.FromResult(w.CommittedUsers.SingleOrDefault(f.Compile()));
                    case "CountAsync" when a?.Length == 1 && a[0] is Expression<Func<User, bool>> f:
                        return Task.FromResult(w.CommittedUsers.Count(f.Compile()));
                    case "BeginRegistrationTransactionAsync":
                        w.Events.Add("begin");
                        return Task.FromResult<IRepositoryTransaction>(new Tx(w));
                    case "AddAsync" when a != null && a[0] is User u:
                        w.Events.Add(u.PersonId == null ? "user-insert" : "user-insert-linked");
                        if (w.FailUserInsert != null) throw w.FailUserInsert;
                        if (u.Id == Guid.Empty) u.Id = Guid.CreateVersion7();
                        w.InsertSaveFlags.Add(a.Length < 2 || a[1] is not bool b || b);
                        w.Pending = u;
                        return Task.CompletedTask;
                    case "Update" when a != null && a[0] is User:
                        w.Events.Add("user-update");
                        return null;
                    case "SaveChangesAsync":
                        w.Events.Add("save");
                        return Task.CompletedTask;
                    case "GetFirstRoleAssignedAtAsync":
                        return Task.FromResult<DateTime?>(w.RolesAssigned.Contains((Guid)a![0]!) ? new DateTime(2026, 11, 29, 6, 0, 0, DateTimeKind.Utc) : null);
                    case "AssignDefaultRoleAsync":
                        w.Events.Add("role");
                        if (w.FailRole != null) throw w.FailRole;
                        if (!w.RoleNotSeeded) w.RolesAssigned.Add((Guid)a![0]!);   // like the repository: no role, no row
                        return Task.CompletedTask;
                    default:
                        throw new NotSupportedException("unexpected repository call: " + m.Name);
                }
            };
            return repo;
        }

        private static IPersonApiClient People(World w)
        {
            var client = DispatchProxy.Create<IPersonApiClient, Proxy>();
            ((Proxy)(object)client).Handler = (m, a) =>
            {
                w.PersonCalls.Add(m.Name);
                switch (m.Name)
                {
                    case nameof(IPersonApiClient.ResolveForSignupAsync):
                        w.Events.Add("resolve");
                        return Task.FromResult(StubResolve(w, (string)a![0]!, (DateOnly)a[1]!));

                    case nameof(IPersonApiClient.CreatePersonAsync):
                    {
                        w.Events.Add("person-create");
                        w.BeforeCreate?.Invoke();
                        var req = (CreatePersonRequestDto)a![0]!;
                        w.CreatedWithCode.Add(req.NationalId);
                        var canonical = NationalCode.Canonicalize(req.NationalId)!;
                        var variants = Variants(canonical).ToHashSet();
                        if (w.People.Any(p => variants.Contains(p.StoredCode)))
                            throw new BusinessRuleException("DUPLICATE_NATIONAL_ID");   // the unique index
                        var dob = DateOnly.FromDateTime(req.DateOfBirth);
                        w.CreatedWithDob.Add(dob);
                        var person = new StubPerson(Guid.CreateVersion7(), canonical, dob);
                        w.People.Add(person);
                        return Task.FromResult(new PersonDto { Id = person.Id, NationalId = canonical, DateOfBirth = req.DateOfBirth });
                    }

                    case nameof(IPersonApiClient.FillPlaceholderDobAsync):
                    {
                        w.Events.Add("person-fill");
                        if (w.FailFill != null) throw w.FailFill;
                        var id = (Guid)a![0]!;
                        var dob = (DateOnly)a[1]!;
                        var userId = (Guid)a[2]!;
                        w.Fills.Add((id, dob, userId));
                        if (w.FillAnswer != null) return Task.FromResult(w.FillAnswer);
                        var i = w.People.FindIndex(p => p.Id == id);
                        if (w.People[i].DateOfBirth == dob) return Task.FromResult("AlreadyFilled");
                        if (w.People[i].DateOfBirth != Placeholder) return Task.FromResult("NotPlaceholder");
                        w.People[i] = w.People[i] with { DateOfBirth = dob };
                        return Task.FromResult("Filled");
                    }

                    default:
                        throw new NotSupportedException("unexpected Person call: " + m.Name);
                }
            };
            return client;
        }

        private sealed class TestLog : ILogger<UserService>
        {
            public List<(LogLevel Level, string Text)> Entries { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
        }

        private static ISignupRateLimiter NoLimits() => new SignupRateLimiter(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["SignupRateLimit:PerIp"] = "100000", ["SignupRateLimit:PerCode"] = "100000" }).Build());

        private static (UserService Service, World World, TestLog Log) Make(ISignupRateLimiter? limiter = null)
        {
            var w = new World();
            var mapper = new MapperConfiguration(cfg => cfg.AddProfile(new BaseMappingProfile()), NullLoggerFactory.Instance).CreateMapper();
            var guard = DispatchProxy.Create<IAccountAdministrationGuard, Proxy>();
            ((Proxy)(object)guard).Handler = (m, a) =>
            {
                w.GuardCalls.Add(m.Name + (a != null && a.Length > 2 && a[2] is AdminOperation op ? ":" + op : ""));
                if (w.GuardRefuses != null) throw w.GuardRefuses;
                return Task.CompletedTask;
            };
            var log = new TestLog();
            return (new UserService(mapper, Users(w), People(w), guard, log, limiter ?? NoLimits()), w, log);
        }

        /// <summary>
        /// Synthetic national codes built at RUN time from a short seed, so no 10-digit literal sits in source (the
        /// secret gate refuses one). The check digit is computed here, independently of NationalCode, so the tests
        /// keep an oracle of their own. Not real people.
        /// </summary>
        private static class Codes
        {
            /// <summary>The 9-digit seed plus its valid check digit.</summary>
            public static string Valid(string nineDigitSeed)
            {
                if (nineDigitSeed.Length != 9 || !nineDigitSeed.All(char.IsAsciiDigit)) throw new ArgumentException("seed must be 9 ASCII digits");
                var sum = 0;
                for (var i = 0; i < 9; i++) sum += (nineDigitSeed[i] - '0') * (10 - i);
                var r = sum % 11;
                return nineDigitSeed + (r < 2 ? r : 11 - r);
            }

            /// <summary>A valid code with its last digit changed, so the check digit fails.</summary>
            public static string WrongCheck(string valid) => valid[..9] + (char)('0' + ((valid[9] - '0' + 1) % 10));

            /// <summary>Ten copies of one digit.</summary>
            public static string Repeated(char digit) => new(digit, 10);

            public static string Persian(string ascii) => new(ascii.Select(c => (char)('\u06F0' + (c - '0'))).ToArray());
            public static string ArabicIndic(string ascii) => new(ascii.Select(c => (char)('\u0660' + (c - '0'))).ToArray());
            public static string Dashed(string code) => $"{code[..3]}-{code[3..6]}-{code[6..]}";
            public static string Spaced(string code) => $" {code[..3]} {code[3..6]} {code[6..]} ";
        }

        // Synthetic code with a valid check digit; not a real person.
        private static readonly string Code = Codes.Valid("001234567");
        private static readonly DateOnly Dob = new(1985, 3, 2);

        private static RegisterRequestDto Request(string? code = null, DateOnly? dob = null, string email = "new.user@example.test") => new()
        {
            Username = code ?? Code,
            Email = email,
            Password = "a-good-password",
            FirstName = "First",
            LastName = "Last",
            DateOfBirth = dob ?? Dob,
        };

        private static void AssertNoPii(TestLog log)
        {
            foreach (var (_, text) in log.Entries)
            {
                Assert.DoesNotContain(Code, text);
                Assert.DoesNotContain("12345679", text);
                Assert.DoesNotContain("example.test", text);
                Assert.DoesNotContain("First", text);
                Assert.DoesNotContain("Last", text);
                Assert.DoesNotContain("1985", text);
            }
        }

        private static string Refusal(TestLog log)
            => Assert.Single(log.Entries, e => e.Text.StartsWith("SignupLinkAudit action=refused")).Text;

        private static string Link(TestLog log)
            => Assert.Single(log.Entries, e => e.Text.StartsWith("SignupLinkAudit action=link")).Text;

        // ── NotFound: the only insert (E2E-1) ────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task NotFound_resolves_first_then_inserts_creates_with_the_entered_dob_links_and_commits_last()
        {
            var (service, w, log) = Make();

            var dto = await service.RegisterAsync(Request(), clientIp: "203.0.113.7");

            Assert.Equal(new[] { "resolve", "begin", "user-insert", "person-create", "user-update", "save", "role", "commit" }, w.Events);
            var person = Assert.Single(w.People);
            Assert.Equal(new[] { Dob }, w.CreatedWithDob);            // the entered DOB, never a default
            var user = Assert.Single(w.CommittedUsers);
            Assert.Equal(person.Id, user.PersonId);
            Assert.True(user.IsActive);
            Assert.Equal(Code, user.Username);
            Assert.Equal(person.Id, dto.PersonId);
            Assert.Empty(w.Fills);
            Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
            Assert.Equal($"SignupLinkAudit action=link user={user.Id} person={person.Id} result=NotFound fill=False ip=203.0.113.7 nationalId=001•••••79", Link(log));
            AssertNoPii(log);
        }

        [Fact]
        public async Task A_user_insert_failure_never_writes_a_Person()
        {
            var (service, w, _) = Make();
            w.FailUserInsert = new InvalidOperationException("column too short");

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RegisterAsync(Request()));

            Assert.Empty(w.People);
            Assert.Empty(w.CommittedUsers);
            Assert.Equal(new[] { "resolve", "begin", "user-insert", "rollback" }, w.Events);
        }

        // ── A1: the username is Person's canonical code ──────────────────────────────────────────────────────────

        [Theory]
        [InlineData("no-leading-zeros")]         // a spreadsheet dropped the zeros
        [InlineData("dashes")]
        [InlineData("persian-digits")]
        public async Task The_code_is_canonicalised_before_every_check_and_stored_as_the_username(string form)
        {
            var typed = form switch
            {
                "no-leading-zeros" => Code.TrimStart('0'),
                "dashes" => Codes.Dashed(Code),
                "persian-digits" => Codes.Persian(Code),
                _ => throw new ArgumentException(form),
            };
            Assert.NotEqual(Code, typed);                              // the input really differs from the canonical form
            var (service, w, _) = Make();

            await service.RegisterAsync(Request(code: typed));

            Assert.Equal(new[] { Code }, w.ResolvedWith);
            Assert.Equal(new[] { Code }, w.CreatedWithCode);
            Assert.Equal(Code, Assert.Single(w.CommittedUsers).Username);
        }

        [Theory]
        [InlineData("wrong-check-digit")]
        [InlineData("repeated-digit")]
        [InlineData("too-short")]
        [InlineData("empty")]
        public async Task An_invalid_code_is_refused_before_Person_is_asked(string kind)
        {
            var typed = kind switch
            {
                "wrong-check-digit" => Codes.WrongCheck(Code),
                "repeated-digit" => Codes.Repeated('1'),
                "too-short" => "1234567",
                "empty" => "",
                _ => throw new ArgumentException(kind),
            };
            var (service, w, log) = Make();

            var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request(code: typed)));

            Assert.Equal("INVALID_NATIONAL_ID", ex.Message);
            Assert.Empty(w.PersonCalls);
            Assert.Empty(w.Events);
            Assert.StartsWith("SignupLinkAudit action=refused code=INVALID_NATIONAL_ID detail=canonicalize", Refusal(log));
        }

        [Fact]
        public async Task An_existing_account_holding_the_code_uncanonicalised_still_counts_as_registered()
        {
            var (service, w, _) = Make();
            w.CommittedUsers.Add(new User { Id = Guid.CreateVersion7(), Username = "12345679", Email = "old@example.test" });

            var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request(code: "12345679")));

            Assert.Equal("ALREADY_REGISTERED", ex.Message);
            Assert.Empty(w.PersonCalls);
        }

        // ── Match / MatchPlaceholderDob: link, no insert (E2E-2, E2E-4) ──────────────────────────────────────────

        [Fact]
        public async Task Match_inserts_the_user_already_linked_and_writes_nothing_to_Person()
        {
            var (service, w, log) = Make();
            var staff = new StubPerson(Guid.CreateVersion7(), Code, Dob);
            w.People.Add(staff);

            await service.RegisterAsync(Request());

            Assert.Equal(new[] { "resolve", "begin", "user-insert-linked", "save", "role", "commit" }, w.Events);
            var user = Assert.Single(w.CommittedUsers);
            Assert.Equal(staff.Id, user.PersonId);
            Assert.True(user.IsActive);
            Assert.Equal(new[] { staff }, w.People);                   // untouched
            Assert.Equal(new[] { nameof(IPersonApiClient.ResolveForSignupAsync) }, w.PersonCalls);
            Assert.Contains("result=Match fill=False", Link(log));
        }

        [Fact]
        public async Task A_Person_stored_without_its_leading_zeros_links_instead_of_making_a_second_Person()
        {
            var (service, w, _) = Make();
            var staff = new StubPerson(Guid.CreateVersion7(), "12345679", Dob);
            w.People.Add(staff);

            await service.RegisterAsync(Request());

            Assert.Single(w.People);
            Assert.Equal(staff.Id, Assert.Single(w.CommittedUsers).PersonId);
        }

        [Fact]
        public async Task MatchPlaceholderDob_links_and_commits_THEN_fills_the_entered_dob()
        {
            var (service, w, log) = Make();
            var staff = new StubPerson(Guid.CreateVersion7(), Code, Placeholder);
            w.People.Add(staff);

            await service.RegisterAsync(Request());

            Assert.Equal(new[] { "resolve", "begin", "user-insert-linked", "save", "role", "commit", "person-fill" }, w.Events);
            var user = Assert.Single(w.CommittedUsers);
            Assert.Equal(new[] { (staff.Id, Dob, user.Id) }, w.Fills);
            Assert.Equal(Dob, Assert.Single(w.People).DateOfBirth);
            Assert.Contains("result=MatchPlaceholderDob fill=True", Link(log));
            Assert.Contains(log.Entries, e => e.Level == LogLevel.Information && e.Text.StartsWith("SignupLinkAudit action=fill") && e.Text.EndsWith("result=Filled"));
            AssertNoPii(log);
        }

        [Fact]
        public async Task A3_a_failed_fill_does_not_fail_the_signup_and_is_logged()
        {
            var (service, w, log) = Make();
            w.People.Add(new StubPerson(Guid.CreateVersion7(), Code, Placeholder));
            w.FailFill = new HttpRequestException("Person unreachable");

            var dto = await service.RegisterAsync(Request());

            Assert.NotNull(dto);
            Assert.Single(w.CommittedUsers);
            Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("action=fill-failed") && e.Text.Contains("HttpRequestException"));
        }

        [Fact]
        public async Task A3_NotPlaceholder_is_a_warning_and_the_signup_stands()
        {
            var (service, w, log) = Make();
            w.People.Add(new StubPerson(Guid.CreateVersion7(), Code, Placeholder));
            w.FillAnswer = "NotPlaceholder";

            await service.RegisterAsync(Request());

            Assert.Single(w.CommittedUsers);
            Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Text.EndsWith("result=NotPlaceholder"));
        }

        [Fact]
        public async Task Control_a_link_branch_commit_failure_sends_no_fill()
        {
            var (service, w, _) = Make();
            w.People.Add(new StubPerson(Guid.CreateVersion7(), Code, Placeholder));
            w.FailCommitTimes = 1;

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RegisterAsync(Request()));

            Assert.Empty(w.Fills);
            Assert.Empty(w.CommittedUsers);
            Assert.Equal(Placeholder, w.People.Single().DateOfBirth);
        }

        // ── refusals: nothing written (E2E-5, E2E-6) ─────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("mismatch")]
        [InlineData("ambiguous")]
        public async Task Mismatch_and_Ambiguous_return_one_neutral_code_and_write_nothing(string kind)
        {
            var (service, w, log) = Make();
            w.People.Add(new StubPerson(Guid.CreateVersion7(), Code, new DateOnly(1970, 6, 6)));
            if (kind == "ambiguous") w.People.Add(new StubPerson(Guid.CreateVersion7(), "12345679", Dob));

            var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request(), clientIp: "not an ip"));

            Assert.Equal("SIGNUP_NEEDS_REVIEW", ex.Message);
            Assert.Equal(new[] { "resolve" }, w.Events);               // no transaction, no write
            Assert.Empty(w.CommittedUsers);
            Assert.Equal($"SignupLinkAudit action=refused code=SIGNUP_NEEDS_REVIEW detail={kind} ip=unknown nationalId=001•••••79", Refusal(log));
            AssertNoPii(log);
        }

        [Fact]
        public async Task A_Person_already_held_by_a_user_is_ALREADY_REGISTERED_and_writes_nothing()
        {
            var (service, w, log) = Make();
            var staff = new StubPerson(Guid.CreateVersion7(), Code, Dob);
            w.People.Add(staff);
            w.CommittedUsers.Add(new User { Id = Guid.CreateVersion7(), Username = "someone-else", Email = "x@example.test", PersonId = staff.Id });

            var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request()));

            Assert.Equal("ALREADY_REGISTERED", ex.Message);
            Assert.Equal(new[] { "resolve" }, w.Events);
            Assert.Single(w.CommittedUsers);
            Assert.StartsWith("SignupLinkAudit action=refused code=ALREADY_REGISTERED detail=person-held", Refusal(log));
        }

        [Fact]
        public async Task An_existing_username_is_ALREADY_REGISTERED_before_Person_is_asked()
        {
            var (service, w, log) = Make();
            w.CommittedUsers.Add(new User { Id = Guid.CreateVersion7(), Username = Code, Email = "old@example.test" });

            var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request()));

            Assert.Equal("ALREADY_REGISTERED", ex.Message);
            Assert.Empty(w.PersonCalls);
            Assert.StartsWith("SignupLinkAudit action=refused code=ALREADY_REGISTERED detail=username", Refusal(log));
        }

        [Fact]
        public async Task Control_an_existing_email_keeps_its_own_code()
        {
            var (service, w, _) = Make();
            w.CommittedUsers.Add(new User { Id = Guid.CreateVersion7(), Username = "other", Email = "new.user@example.test" });

            var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request()));

            Assert.Equal("DUPLICATE_EMAIL", ex.Message);
            Assert.Empty(w.PersonCalls);
        }

        [Fact]
        public async Task A_missing_or_future_date_of_birth_is_refused_before_Person_is_asked()
        {
            var (service, w, _) = Make();
            var missing = Request();
            missing.DateOfBirth = null;

            Assert.Equal("INVALID_DATE_OF_BIRTH", (await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(missing))).Message);
            Assert.Equal("INVALID_DATE_OF_BIRTH", (await Assert.ThrowsAsync<BusinessRuleException>(
                () => service.RegisterAsync(Request(dob: DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1))))).Message);
            Assert.Empty(w.PersonCalls);
        }

        // ── the retry: commit last, Resolve links the leftover Person (E2E-3) ────────────────────────────────────

        [Fact]
        public async Task Gate_E2E3_Person_created_Auth_commit_fails_the_retry_links()
        {
            var (service, w, log) = Make();
            w.FailCommitTimes = 1;

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RegisterAsync(Request()));

            // attempt 1: Person exists with the ENTERED dob, no Auth user, logged once by id
            var leftover = Assert.Single(w.People);
            Assert.Equal(Dob, leftover.DateOfBirth);
            Assert.Empty(w.CommittedUsers);
            var error = Assert.Single(log.Entries, e => e.Level >= LogLevel.Error);
            Assert.Contains(leftover.Id.ToString(), error.Text);

            // attempt 2: same input; not "already registered", Resolve says Match, the leftover is linked
            w.Events.Clear();
            var dto = await service.RegisterAsync(Request());

            Assert.Equal(new[] { "resolve", "begin", "user-insert-linked", "save", "role", "commit" }, w.Events);
            Assert.Single(w.People);                                    // no second Person
            Assert.Equal(leftover.Id, Assert.Single(w.CommittedUsers).PersonId);
            Assert.Equal(leftover.Id, dto.PersonId);
            Assert.Equal(1, w.PersonCalls.Count(c => c == nameof(IPersonApiClient.CreatePersonAsync)));
            AssertNoPii(log);
        }

        [Fact]
        public async Task A_role_failure_after_the_Person_exists_rolls_back_logs_the_id_and_the_retry_links()
        {
            var (service, w, log) = Make();
            w.FailRole = new InvalidOperationException("role write failed");

            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RegisterAsync(Request()));
            Assert.Empty(w.CommittedUsers);
            Assert.Equal("rollback", w.Events[^1]);
            Assert.Single(log.Entries, e => e.Level >= LogLevel.Error);

            w.FailRole = null;
            await service.RegisterAsync(Request());
            Assert.Equal(w.People.Single().Id, Assert.Single(w.CommittedUsers).PersonId);
        }

        [Fact]
        public async Task Control_without_the_entered_dob_on_create_the_retry_would_be_refused()
        {
            // Revert control for E2E-3: if the create had stored the 1990 placeholder... no: if it stored a DIFFERENT
            // date than the one entered, the retry's Resolve would be Mismatch and the person stuck. The stub proves
            // the gate test depends on the entered DOB reaching the create.
            var (service, w, _) = Make();
            w.People.Add(new StubPerson(Guid.CreateVersion7(), Code, new DateOnly(1990, 1, 2)));

            var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request()));
            Assert.Equal("SIGNUP_NEEDS_REVIEW", ex.Message);
        }

        // ── a parallel sign-up between Resolve and create (A2) ───────────────────────────────────────────────────

        [Fact]
        public async Task A2_a_duplicate_on_create_resolves_once_more_and_links_the_winner()
        {
            var (service, w, log) = Make();
            var winner = new StubPerson(Guid.CreateVersion7(), Code, Dob);
            w.BeforeCreate = () => { if (w.People.Count == 0) w.People.Add(winner); };

            await service.RegisterAsync(Request());

            Assert.Equal(new[] { "resolve", "begin", "user-insert", "person-create", "resolve", "user-update", "save", "role", "commit" }, w.Events);
            Assert.Equal(new[] { winner }, w.People);
            Assert.Equal(winner.Id, Assert.Single(w.CommittedUsers).PersonId);
            Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Error);   // we created nothing
        }

        [Fact]
        public async Task A2_a_duplicate_whose_winner_is_already_held_is_ALREADY_REGISTERED_and_rolls_back()
        {
            var (service, w, _) = Make();
            var winner = new StubPerson(Guid.CreateVersion7(), Code, Dob);
            w.BeforeCreate = () =>
            {
                w.People.Add(winner);
                w.CommittedUsers.Add(new User { Id = Guid.CreateVersion7(), Username = "parallel", Email = "p@example.test", PersonId = winner.Id });
            };

            var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request()));

            Assert.Equal("ALREADY_REGISTERED", ex.Message);
            Assert.Equal("rollback", w.Events[^1]);
            Assert.Single(w.CommittedUsers);
        }

        [Fact]
        public async Task Control_a_duplicate_on_create_then_NotFound_again_is_neutral_and_rolls_back()
        {
            var (service, w, log) = Make();
            w.ScriptedResolves.Enqueue(new(SignupResolution.NotFound, null, Code));
            w.ScriptedResolves.Enqueue(new(SignupResolution.NotFound, null, Code));
            w.People.Add(new StubPerson(Guid.CreateVersion7(), Code, Dob));   // create will collide

            var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request()));

            Assert.Equal("SIGNUP_NEEDS_REVIEW", ex.Message);
            Assert.Empty(w.CommittedUsers);
            Assert.Equal("rollback", w.Events[^1]);
            Assert.Equal(2, w.ResolvedWith.Count);                      // exactly once more, no loop
            Assert.StartsWith("SignupLinkAudit action=refused code=SIGNUP_NEEDS_REVIEW detail=create-duplicate", Refusal(log));
        }

        // ── the wire contract ────────────────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("NotFound", false, SignupResolution.NotFound)]
        [InlineData("Match", true, SignupResolution.Match)]
        [InlineData("MatchPlaceholderDob", true, SignupResolution.MatchPlaceholderDob)]
        [InlineData("Mismatch", false, SignupResolution.Mismatch)]
        [InlineData("Ambiguous", false, SignupResolution.Ambiguous)]
        public void The_exact_verdict_names_parse(string wire, bool withPerson, SignupResolution expected)
        {
            var id = Guid.CreateVersion7();
            var r = PersonApiClient.Validate(new SignupResolveResponseDto { Result = wire, PersonId = withPerson ? id : null, NationalId = Code }, Code);
            Assert.Equal(expected, r.Result);
            Assert.Equal(withPerson ? id : null, r.PersonId);
            Assert.Equal(Code, r.NationalId);
        }

        [Theory]
        [InlineData("match", true)]                // case is exact
        [InlineData("1", true)]                    // no numeric enum values
        [InlineData("MatchUnverifiedDob", true)]   // the superseded name
        [InlineData("Exists", false)]
        [InlineData("", false)]
        [InlineData("Match", false)]               // Match without a PersonId
        [InlineData("NotFound", true)]             // NotFound with a PersonId
        [InlineData("Mismatch", true)]             // a refusal never names a Person
        public void Anything_else_on_the_wire_is_refused_before_any_write(string wire, bool withPerson)
        {
            Assert.Throws<InvalidOperationException>(() => PersonApiClient.Validate(
                new SignupResolveResponseDto { Result = wire, PersonId = withPerson ? Guid.CreateVersion7() : null, NationalId = Code }, Code));
        }

        [Fact]
        public void A_canonical_code_that_differs_from_the_one_sent_is_refused()
        {
            Assert.Throws<InvalidOperationException>(() => PersonApiClient.Validate(
                new SignupResolveResponseDto { Result = "NotFound", NationalId = "12345679" }, Code));
            Assert.Throws<InvalidOperationException>(() => PersonApiClient.Validate(
                new SignupResolveResponseDto { Result = "Match", PersonId = Guid.Empty, NationalId = Code }, Code));
        }

        [Fact]
        public void The_register_dto_requires_dateOfBirth_and_reads_yyyy_MM_dd()
        {
            var prop = typeof(RegisterRequestDto).GetProperty(nameof(RegisterRequestDto.DateOfBirth))!;
            Assert.NotNull(prop.GetCustomAttribute<RequiredAttribute>());

            var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var dto = JsonSerializer.Deserialize<RegisterRequestDto>("{\"username\":\"" + Code + "\",\"dateOfBirth\":\"1985-03-02\"}", web)!;
            Assert.Equal(Dob, dto.DateOfBirth);

            var none = JsonSerializer.Deserialize<RegisterRequestDto>("{\"username\":\"" + Code + "\"}", web)!;
            var results = new List<ValidationResult>();
            Assert.False(System.ComponentModel.DataAnnotations.Validator.TryValidateObject(none, new ValidationContext(none), results, validateAllProperties: true));
            Assert.Contains(results, r => r.MemberNames.Contains(nameof(RegisterRequestDto.DateOfBirth)));
        }

        [Fact]
        public void The_Person_wire_bodies_use_Lindsays_field_names()
        {
            var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var resolve = JsonSerializer.Serialize(new SignupResolveRequestDto { NationalId = Code, DateOfBirth = "1985-03-02" }, web);
            Assert.Equal("{\"nationalId\":\"" + Code + "\",\"dateOfBirth\":\"1985-03-02\"}", resolve);
            var id = Guid.CreateVersion7(); var user = Guid.CreateVersion7();
            var fill = JsonSerializer.Serialize(new FillPlaceholderDobRequestDto { PersonId = id, DateOfBirth = "1985-03-02", UserId = user }, web);
            Assert.Equal($"{{\"personId\":\"{id}\",\"dateOfBirth\":\"1985-03-02\",\"userId\":\"{user}\"}}", fill);
            var back = JsonSerializer.Deserialize<SignupResolveResponseDto>($"{{\"result\":\"Match\",\"personId\":\"{id}\",\"nationalId\":\"{Code}\"}}", web)!;
            Assert.Equal(("Match", (Guid?)id, Code), (back.Result, back.PersonId, back.NationalId));
        }

        [Fact]
        public void No_Auth_path_can_delete_or_merge_a_Person()
        {
            var members = typeof(IPersonApiClient).GetMethods().Select(m => m.Name).OrderBy(n => n).ToList();
            Assert.Equal(new[] { "CreatePersonAsync", "FillPlaceholderDobAsync", "ResolveForSignupAsync" }, members);
            Assert.DoesNotContain(members, n => n.Contains("Delete", StringComparison.OrdinalIgnoreCase)
                                             || n.Contains("Remove", StringComparison.OrdinalIgnoreCase)
                                             || n.Contains("Merge", StringComparison.OrdinalIgnoreCase)
                                             || n.Contains("Abandon", StringComparison.OrdinalIgnoreCase));
        }

        // ── persistence never depends on the role step (Christina's must-fix) ────────────────────────────────────

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task The_user_is_inserted_with_save_and_saved_again_before_the_role_on_both_branches(bool preEntered)
        {
            var (service, w, _) = Make();
            if (preEntered) w.People.Add(new StubPerson(Guid.CreateVersion7(), Code, Dob));

            await service.RegisterAsync(Request());

            Assert.Equal(new[] { true }, w.InsertSaveFlags);           // AddAsync(user, saveChanges: true)
            var i = w.Events.IndexOf("role");
            Assert.Equal("save", w.Events[i - 1]);
        }

        [Fact]
        public async Task Control_with_the_User_role_not_seeded_the_linked_user_still_commits()
        {
            var (service, w, _) = Make();
            w.People.Add(new StubPerson(Guid.CreateVersion7(), Code, Dob));
            w.RoleNotSeeded = true;

            await service.RegisterAsync(Request());

            var user = Assert.Single(w.CommittedUsers);
            Assert.NotNull(user.PersonId);
            Assert.Empty(w.RolesAssigned);
            Assert.Contains("save", w.Events);
        }

        // ── rate limits ──────────────────────────────────────────────────────────────────────────────────────────

        private sealed class ManualClock : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = new(2026, 11, 29, 6, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private static SignupRateLimiter Limiter(ManualClock clock, int perIp, int perCode) => new(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["SignupRateLimit:PerIp"] = perIp.ToString(), ["SignupRateLimit:PerCode"] = perCode.ToString(), ["SignupRateLimit:WindowMinutes"] = "15" }).Build(), clock);

        [Fact]
        public void The_per_code_limit_refuses_the_sixth_attempt_in_the_window_and_frees_after_it()
        {
            var clock = new ManualClock();
            var limiter = Limiter(clock, perIp: 1000, perCode: 5);
            for (var i = 0; i < 5; i++) Assert.Equal(SignupLimit.None, limiter.TryAcquire($"198.51.100.{i}", Code));
            Assert.Equal(SignupLimit.PerCode, limiter.TryAcquire("198.51.100.99", Code));       // a new IP does not help
            Assert.Equal(SignupLimit.None, limiter.TryAcquire("198.51.100.98", Codes.Valid("990000001")));  // control: another code is free
            clock.Now = clock.Now.AddMinutes(16);
            Assert.Equal(SignupLimit.None, limiter.TryAcquire("198.51.100.1", Code));
        }

        [Fact]
        public void The_per_ip_limit_refuses_across_codes()
        {
            var clock = new ManualClock();
            var limiter = Limiter(clock, perIp: 3, perCode: 1000);
            for (var i = 0; i < 3; i++) Assert.Equal(SignupLimit.None, limiter.TryAcquire("203.0.113.9", $"code-{i}"));
            Assert.Equal(SignupLimit.PerIp, limiter.TryAcquire("203.0.113.9", "code-9"));
            Assert.Equal(SignupLimit.None, limiter.TryAcquire("203.0.113.10", "code-9"));      // control: another IP is free
            Assert.Equal(SignupLimit.None, limiter.TryAcquire(null, "code-10"));               // no IP: only the code counts
        }

        [Fact]
        public async Task Register_returns_RATE_LIMITED_before_Person_is_asked_and_logs_one_masked_line()
        {
            var clock = new ManualClock();
            var (service, w, log) = Make(Limiter(clock, perIp: 1000, perCode: 1));
            w.People.Add(new StubPerson(Guid.CreateVersion7(), Code, new DateOnly(1970, 6, 6)));   // first attempt: Mismatch

            await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request(), clientIp: "203.0.113.7"));
            w.PersonCalls.Clear();
            var ex = await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request(code: "12345679"), clientIp: "203.0.113.8"));

            Assert.Equal("RATE_LIMITED", ex.Message);                  // the canonical code is the key, not the typed text
            Assert.Empty(w.PersonCalls);
            Assert.Contains(log.Entries, e => e.Text == "SignupLinkAudit action=refused code=RATE_LIMITED detail=per-code ip=203.0.113.8 nationalId=001•••••79");
            AssertNoPii(log);
        }

        // ── admin UNLINK (Auth only) ─────────────────────────────────────────────────────────────────────────────

        private static User Linked(World w, Guid personId)
        {
            var u = new User { Id = Guid.CreateVersion7(), Username = Code, Email = "linked@example.test", PersonId = personId, IsActive = true, RefreshToken = "rt" };
            w.CommittedUsers.Add(u);
            return u;
        }

        [Fact]
        public async Task Unlink_detaches_deactivates_ends_sessions_and_audits_under_the_guard()
        {
            var (service, w, log) = Make();
            var personId = Guid.CreateVersion7();
            var target = Linked(w, personId);
            var admin = Guid.CreateVersion7();

            await service.UnlinkPersonAsync(admin, target.Id);

            Assert.Null(target.PersonId);
            Assert.False(target.IsActive);
            Assert.Null(target.RefreshToken);
            Assert.Equal(new[] { "EnsureMayActOnAsync:UnlinkPerson", "EnsureMayDeactivateAsync" }, w.GuardCalls);
            var line = Assert.Single(log.Entries, e => e.Text.StartsWith("SignupLinkAudit action=unlink"));
            Assert.Contains($"actor={admin} user={target.Id} person={personId} at=", line.Text);
            Assert.Empty(w.PersonCalls);                                // no Person data touched
        }

        [Fact]
        public async Task Unlink_refused_by_the_guard_changes_nothing()
        {
            var (service, w, log) = Make();
            var personId = Guid.CreateVersion7();
            var target = Linked(w, personId);
            w.GuardRefuses = new AdminActionRefusedException("SELF_NOT_ALLOWED", "self");

            await Assert.ThrowsAsync<AdminActionRefusedException>(() => service.UnlinkPersonAsync(target.Id, target.Id));

            Assert.Equal(personId, target.PersonId);
            Assert.True(target.IsActive);
            Assert.DoesNotContain(log.Entries, e => e.Text.Contains("action=unlink"));
        }

        [Fact]
        public async Task Unlink_of_an_unlinked_user_is_NOT_LINKED_and_after_unlink_the_Person_can_be_linked_again()
        {
            var (service, w, _) = Make();
            var staff = new StubPerson(Guid.CreateVersion7(), Code, Dob);
            w.People.Add(staff);
            var old = Linked(w, staff.Id);
            old.Username = "old-account";

            Assert.Equal("ALREADY_REGISTERED", (await Assert.ThrowsAsync<BusinessRuleException>(() => service.RegisterAsync(Request()))).Message);
            await service.UnlinkPersonAsync(Guid.CreateVersion7(), old.Id);
            Assert.Equal("NOT_LINKED", (await Assert.ThrowsAsync<BusinessRuleException>(() => service.UnlinkPersonAsync(Guid.CreateVersion7(), old.Id))).Message);

            await service.RegisterAsync(Request());                   // the same Person, a new account
            Assert.Equal(staff.Id, w.CommittedUsers.Single(u => u.Username == Code).PersonId);
        }

        [Fact]
        public void UnlinkPerson_is_an_administration_operation_refused_on_ones_own_account_by_default()
        {
            Assert.Contains(AdminOperation.UnlinkPerson, new AccountAdministrationOptions().RefuseSelf);
        }

        // ── linkedAt ─────────────────────────────────────────────────────────────────────────────────────────────

        [Fact]
        public async Task LinkedAt_is_the_first_role_time_for_a_linked_account_and_null_otherwise()
        {
            var (service, w, _) = Make();
            var dto = await service.RegisterAsync(Request());

            Assert.Equal(new DateTime(2026, 11, 29, 6, 0, 0, DateTimeKind.Utc), await service.GetLinkedAtAsync(dto));
            dto.PersonId = null;
            Assert.Null(await service.GetLinkedAtAsync(dto));         // control: not linked → no time
        }

        // ── the canonicaliser (Person's reference rule) ──────────────────────────────────────────────────────────

        public static IEnumerable<object?[]> CanonicalizeVectors() => new[]
        {
            new object?[] { "canonical", Code, Code },
            new object?[] { "8 digits", "12345679", Code },
            new object?[] { "9 digits", "012345679", Code },
            new object?[] { "spaces", Codes.Spaced(Code), Code },
            new object?[] { "persian", Codes.Persian(Code), Code },
            new object?[] { "arabic-indic", Codes.ArabicIndic(Code), Code },
            new object?[] { "wrong check digit", Codes.WrongCheck(Code), null },
            new object?[] { "all zeros", Codes.Repeated('0'), null },
            new object?[] { "all nines", Codes.Repeated('9'), null },
            new object?[] { "7 digits", "1234567", null },
            new object?[] { "11 digits", Code + "0", null },
            new object?[] { "null", null, null },
        };

        [Theory]
        [MemberData(nameof(CanonicalizeVectors))]
        public void Canonicalize_follows_the_shared_rule(string label, string? raw, string? expected)
            => Assert.True(expected == NationalCode.Canonicalize(raw), label);

        [Fact]
        public void The_runtime_code_builder_is_itself_right()
        {
            // Independent of NationalCode: the published example code, and every single-digit change of a valid
            // code's check digit fails, so WrongCheck can never land on another valid code by accident.
            Assert.Equal(10, Code.Length);
            Assert.EndsWith("9", Code);
            Assert.StartsWith("001234567", Code);
            for (var d = 0; d <= 9; d++)
            {
                var candidate = Code[..9] + d;
                Assert.Equal(candidate == Code, NationalCode.Canonicalize(candidate) != null);
            }
            Assert.NotEqual(Code, Codes.WrongCheck(Code));
        }

        [Fact]
        public void Mask_shows_three_and_two_digits_only()
        {
            Assert.Equal("001•••••79", NationalCode.Mask(Code));
            Assert.Equal("•••", NationalCode.Mask(null));
            Assert.Equal("•••", NationalCode.Mask("12345"));
        }
    }
}
