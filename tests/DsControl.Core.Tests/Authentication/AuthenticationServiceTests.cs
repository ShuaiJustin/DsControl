using System.Security.Cryptography;
using DsControl.Core.Authentication;
using DsControl.TestSupport.Authentication;
using DsControl.TestSupport.Time;
using FluentAssertions;

namespace DsControl.Core.Tests.Authentication;

public sealed class Pbkdf2PasswordHasherTests
{
    [Fact]
    public void Hash_uses_unique_salts_and_verifies_only_the_correct_password()
    {
        var hasher = new Pbkdf2PasswordHasher();

        var first = hasher.Hash("correct horse battery staple");
        var second = hasher.Hash("correct horse battery staple");

        first.Salt.Should().HaveCount(32);
        first.Hash.Should().HaveCount(32);
        second.Salt.Should().NotEqual(first.Salt);
        hasher.Verify("correct horse battery staple", first).Should().BeTrue();
        hasher.Verify("wrong password", first).Should().BeFalse();
    }

    [Fact]
    public void Verify_fails_closed_for_malformed_stored_values()
    {
        var hasher = new Pbkdf2PasswordHasher();

        hasher.Verify("password", new PasswordHash(new byte[31], new byte[32])).Should().BeFalse();
        hasher.Verify("password", new PasswordHash(new byte[32], new byte[31])).Should().BeFalse();
    }

    [Fact]
    public void Hash_rejects_null_empty_and_whitespace_passwords()
    {
        var hasher = new Pbkdf2PasswordHasher();

        var nullPassword = () => hasher.Hash(null!);
        var emptyPassword = () => hasher.Hash(string.Empty);
        var whitespacePassword = () => hasher.Hash("   ");

        nullPassword.Should().Throw<ArgumentException>();
        emptyPassword.Should().Throw<ArgumentException>();
        whitespacePassword.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Verify_matches_the_hard_coded_sha256_known_answer_vector()
    {
        var salt = Convert.FromHexString(
            "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F");
        var expectedHash = Convert.FromHexString(
            "4FBCFB56D3CDAF9F5E064AA70A27E55C80458B4F3DE9D4860927AB565E584E1D");
        var hasher = new Pbkdf2PasswordHasher();

        var verified = hasher.Verify(
            "known-answer-password",
            new PasswordHash(salt, expectedHash));

        verified.Should().BeTrue();
    }

    [Fact]
    public void Password_hash_defensively_copies_secret_bytes_and_redacts_diagnostics()
    {
        var hashBytes = Enumerable.Repeat((byte)17, 32).ToArray();
        var saltBytes = Enumerable.Repeat((byte)29, 32).ToArray();
        var passwordHash = new PasswordHash(saltBytes, hashBytes);

        hashBytes[0] = 99;
        saltBytes[0] = 99;
        var returnedHash = passwordHash.Hash;
        var returnedSalt = passwordHash.Salt;
        returnedHash[0] = 88;
        returnedSalt[0] = 88;

        passwordHash.Hash[0].Should().Be(17);
        passwordHash.Salt[0].Should().Be(29);
        passwordHash.ToString().Should().Contain("[REDACTED]");
    }
}

public sealed class AuthenticationServiceTests
{
    [Fact]
    public async Task Bootstrap_rejects_a_second_administrator()
    {
        var context = AuthenticationTestFactory.Create();

        var first = await BootstrapAsync(context.Service, "first", "first-password");
        var second = await BootstrapAsync(context.Service, "second", "second-password");

        first.Succeeded.Should().BeTrue();
        second.Should().Be(new BootstrapAdministratorResult(
            false,
            null,
            AuthenticationError.AdministratorAlreadyExists));
    }

    [Fact]
    public async Task Usernames_are_normalized_with_trim_and_upper_invariant_for_storage_and_lookup()
    {
        var context = AuthenticationTestFactory.Create();
        await BootstrapAsync(context.Service, "  Administrator  ", "correct-password");

        var result = await LoginAsync(context.Service, "  admiNISTRAtor ", "correct-password");

        result.Succeeded.Should().BeTrue();
        context.Users.GetRequiredUser("ADMINISTRATOR").NormalizedUsername.Should().Be("ADMINISTRATOR");
    }

    [Fact]
    public async Task Fifth_consecutive_failure_locks_the_account_for_ten_minutes()
    {
        var context = await AuthenticationTestFactory.CreateWithAdministratorAsync();

        for (var failure = 1; failure <= 5; failure++)
        {
            var result = await LoginAsync(context.Service, "administrator", "wrong-password");

            result.Should().Be(AuthenticationResult.InvalidCredentials);
            var stored = context.Users.GetRequiredUser("ADMINISTRATOR");
            stored.FailedAttempts.Should().Be(failure);
            stored.LockoutUntil.Should().Be(
                failure == 5 ? context.TimeProvider.GetUtcNow().AddMinutes(10) : null);
        }
    }

    [Fact]
    public async Task Attempts_during_lockout_do_not_increment_failures_or_extend_lockout()
    {
        var context = await AuthenticationTestFactory.CreateWithAdministratorAsync();
        await FailLoginAsync(context, 5);
        var original = context.Users.GetRequiredUser("ADMINISTRATOR");
        context.TimeProvider.Advance(TimeSpan.FromMinutes(2));

        var result = await LoginAsync(context.Service, "administrator", "correct-password");

        result.Should().Be(AuthenticationResult.InvalidCredentials);
        var stored = context.Users.GetRequiredUser("ADMINISTRATOR");
        stored.FailedAttempts.Should().Be(5);
        stored.LockoutUntil.Should().Be(original.LockoutUntil);
    }

    [Fact]
    public async Task Public_failure_is_identical_for_unknown_disabled_wrong_password_and_locked_accounts()
    {
        var unknown = AuthenticationTestFactory.Create();
        var unknownResult = await LoginAsync(unknown.Service, "missing", "some-password");

        var disabled = await AuthenticationTestFactory.CreateWithAdministratorAsync();
        disabled.Users.SetEnabled("ADMINISTRATOR", false);
        var disabledResult = await LoginAsync(disabled.Service, "administrator", "correct-password");

        var wrong = await AuthenticationTestFactory.CreateWithAdministratorAsync();
        var wrongResult = await LoginAsync(wrong.Service, "administrator", "wrong-password");

        var locked = await AuthenticationTestFactory.CreateWithAdministratorAsync();
        await FailLoginAsync(locked, 5);
        var lockedResult = await LoginAsync(locked.Service, "administrator", "correct-password");

        unknownResult.Should().Be(AuthenticationResult.InvalidCredentials);
        disabledResult.Should().Be(unknownResult);
        wrongResult.Should().Be(unknownResult);
        lockedResult.Should().Be(unknownResult);
    }

    [Fact]
    public async Task Sensitive_failure_paths_each_perform_one_dummy_verification()
    {
        var unknownHasher = new CountingPasswordHasher(new FastPasswordHasher());
        var unknown = AuthenticationTestFactory.Create(passwordHasher: unknownHasher);

        await LoginAsync(unknown.Service, "missing", "some-password");

        unknownHasher.VerifyCallCount.Should().Be(1);
        unknownHasher.LastVerifiedHash.Should().NotBeNull();

        var disabledHasher = new CountingPasswordHasher(new FastPasswordHasher());
        var disabled = await AuthenticationTestFactory.CreateWithAdministratorAsync(
            passwordHasher: disabledHasher);
        var disabledStoredHash = disabled.Users.GetRequiredUser("ADMINISTRATOR").PasswordHash.Hash;
        disabled.Users.SetEnabled("ADMINISTRATOR", false);
        disabledHasher.Reset();

        await LoginAsync(disabled.Service, "administrator", "correct-password");

        disabledHasher.VerifyCallCount.Should().Be(1);
        disabledHasher.LastVerifiedHash!.Hash.Should().NotEqual(disabledStoredHash);

        var lockedHasher = new CountingPasswordHasher(new FastPasswordHasher());
        var locked = await AuthenticationTestFactory.CreateWithAdministratorAsync(
            passwordHasher: lockedHasher);
        await FailLoginAsync(locked, 5);
        var lockedStoredHash = locked.Users.GetRequiredUser("ADMINISTRATOR").PasswordHash.Hash;
        lockedHasher.Reset();

        await LoginAsync(locked.Service, "administrator", "correct-password");

        lockedHasher.VerifyCallCount.Should().Be(1);
        lockedHasher.LastVerifiedHash!.Hash.Should().NotEqual(lockedStoredHash);
    }

    [Fact]
    public async Task Wrong_password_path_verifies_the_stored_hash_once()
    {
        var hasher = new CountingPasswordHasher(new FastPasswordHasher());
        var context = await AuthenticationTestFactory.CreateWithAdministratorAsync(
            passwordHasher: hasher);
        var storedHash = context.Users.GetRequiredUser("ADMINISTRATOR").PasswordHash.Hash;
        hasher.Reset();

        await LoginAsync(context.Service, "administrator", "wrong-password");

        hasher.VerifyCallCount.Should().Be(1);
        hasher.LastVerifiedHash!.Hash.Should().Equal(storedHash);
    }

    [Fact]
    public async Task Correct_password_after_lockout_expiry_succeeds_and_resets_failure_state()
    {
        var context = await AuthenticationTestFactory.CreateWithAdministratorAsync();
        await FailLoginAsync(context, 5);
        context.TimeProvider.Advance(TimeSpan.FromMinutes(10));

        var result = await LoginAsync(context.Service, "administrator", "correct-password");

        result.Succeeded.Should().BeTrue();
        result.UserId.Should().Be(context.Users.GetRequiredUser("ADMINISTRATOR").Id);
        var stored = context.Users.GetRequiredUser("ADMINISTRATOR");
        stored.FailedAttempts.Should().Be(0);
        stored.LockoutUntil.Should().BeNull();
    }

    [Fact]
    public async Task Wrong_password_after_lockout_expiry_starts_a_new_failure_sequence()
    {
        var context = await AuthenticationTestFactory.CreateWithAdministratorAsync();
        await FailLoginAsync(context, 5);
        context.TimeProvider.Advance(TimeSpan.FromMinutes(10));

        var result = await LoginAsync(context.Service, "administrator", "wrong-password");

        result.Should().Be(AuthenticationResult.InvalidCredentials);
        var stored = context.Users.GetRequiredUser("ADMINISTRATOR");
        stored.FailedAttempts.Should().Be(1);
        stored.LockoutUntil.Should().BeNull();
    }

    [Fact]
    public async Task Successful_authentication_resets_an_in_progress_failure_sequence()
    {
        var context = await AuthenticationTestFactory.CreateWithAdministratorAsync();
        await FailLoginAsync(context, 3);

        var success = await LoginAsync(context.Service, "administrator", "correct-password");
        var nextFailure = await LoginAsync(context.Service, "administrator", "wrong-password");

        success.Succeeded.Should().BeTrue();
        nextFailure.Should().Be(AuthenticationResult.InvalidCredentials);
        context.Users.GetRequiredUser("ADMINISTRATOR").FailedAttempts.Should().Be(1);
    }

    [Fact]
    public async Task Oversized_or_blank_credentials_fail_with_stable_public_semantics()
    {
        var context = await AuthenticationTestFactory.CreateWithAdministratorAsync();

        var blankUsername = await LoginAsync(context.Service, "   ", "password");
        var longUsername = await LoginAsync(context.Service, new string('u', 65), "password");
        var longPassword = await LoginAsync(context.Service, "administrator", new string('p', 1025));

        blankUsername.Should().Be(AuthenticationResult.InvalidCredentials);
        longUsername.Should().Be(blankUsername);
        longPassword.Should().Be(blankUsername);
    }

    [Fact]
    public async Task Bootstrap_rejects_a_whitespace_only_password()
    {
        var context = AuthenticationTestFactory.Create();

        var result = await BootstrapAsync(context.Service, "administrator", "   ");

        result.Should().Be(new BootstrapAdministratorResult(
            false,
            null,
            AuthenticationError.InvalidInput));
    }

    [Fact]
    public async Task Five_concurrent_failures_across_service_instances_produce_one_lockout()
    {
        var context = AuthenticationTestFactory.Create(
            synchronizedReadCount: 5,
            synchronizedReadBatchCount: 2);
        await BootstrapAsync(context.Service, "administrator", "correct-password");
        var services = Enumerable.Range(0, 5)
            .Select(_ => new AuthenticationService(
                context.Users,
                context.PasswordHasher,
                context.TimeProvider))
            .ToArray();

        await Task.WhenAll(services.Select(
            service => LoginAsync(service, "administrator", "wrong-password")));

        var stored = context.Users.GetRequiredUser("ADMINISTRATOR");
        stored.FailedAttempts.Should().Be(5);
        stored.LockoutUntil.Should().Be(context.TimeProvider.GetUtcNow().AddMinutes(10));
    }

    [Fact]
    public async Task Concurrent_bootstrap_across_service_instances_creates_one_administrator()
    {
        var context = AuthenticationTestFactory.Create(synchronizedBootstrapCount: 2);
        var otherService = new AuthenticationService(
            context.Users,
            context.PasswordHasher,
            context.TimeProvider);

        var results = await Task.WhenAll(
            BootstrapAsync(context.Service, "first", "first-password"),
            BootstrapAsync(otherService, "second", "second-password"));

        results.Count(result => result.Succeeded).Should().Be(1);
        results.Count(result => result.Error == AuthenticationError.AdministratorAlreadyExists)
            .Should().Be(1);
        context.Users.Count.Should().Be(1);
    }

    [Fact]
    public async Task Cryptographic_hash_failure_is_service_unavailable_and_creates_no_user()
    {
        var hasher = new FaultInjectingPasswordHasher(new FastPasswordHasher())
        {
            ThrowOnHash = true,
        };
        var context = AuthenticationTestFactory.Create(passwordHasher: hasher);

        var result = await BootstrapAsync(
            context.Service,
            "administrator",
            "correct-password");

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Be(AuthenticationError.SecurityUnavailable);
        context.Users.Count.Should().Be(0);
    }

    [Fact]
    public async Task Cryptographic_verify_failure_is_service_unavailable_without_changing_state()
    {
        var hasher = new FaultInjectingPasswordHasher(new FastPasswordHasher());
        var context = AuthenticationTestFactory.Create(passwordHasher: hasher);
        await BootstrapAsync(context.Service, "administrator", "correct-password");
        var before = context.Users.GetRequiredUser("ADMINISTRATOR");
        hasher.ThrowOnVerify = true;

        var existingResult = await LoginAsync(
            context.Service,
            "administrator",
            "correct-password");
        var unknownResult = await LoginAsync(
            context.Service,
            "missing",
            "correct-password");

        var after = context.Users.GetRequiredUser("ADMINISTRATOR");
        after.FailedAttempts.Should().Be(before.FailedAttempts);
        after.LockoutUntil.Should().Be(before.LockoutUntil);
        after.PasswordHash.Salt.Should().Equal(before.PasswordHash.Salt);
        after.PasswordHash.Hash.Should().Equal(before.PasswordHash.Hash);
        existingResult.Succeeded.Should().BeFalse();
        existingResult.Error.Should().Be(AuthenticationError.SecurityUnavailable);
        unknownResult.Should().Be(existingResult);
    }

    [Fact]
    public async Task Pre_cancelled_bootstrap_performs_no_hashing_or_persistence()
    {
        var hasher = new CountingPasswordHasher(new FastPasswordHasher());
        var context = AuthenticationTestFactory.Create(passwordHasher: hasher);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var act = () => context.Service.BootstrapAdministratorAsync(
            "administrator",
            "correct-password",
            cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        hasher.HashCallCount.Should().Be(0);
        context.Users.Count.Should().Be(0);
    }

    [Fact]
    public async Task Pre_cancelled_login_performs_no_verification_or_state_change()
    {
        var hasher = new CountingPasswordHasher(new FastPasswordHasher());
        var context = AuthenticationTestFactory.Create(passwordHasher: hasher);
        await BootstrapAsync(context.Service, "administrator", "correct-password");
        var before = context.Users.GetRequiredUser("ADMINISTRATOR");
        hasher.Reset();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var act = () => context.Service.LoginAsync(
            "administrator",
            "correct-password",
            cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        hasher.HashCallCount.Should().Be(0);
        hasher.VerifyCallCount.Should().Be(0);
        var after = context.Users.GetRequiredUser("ADMINISTRATOR");
        after.FailedAttempts.Should().Be(before.FailedAttempts);
        after.LockoutUntil.Should().Be(before.LockoutUntil);
        after.PasswordHash.Salt.Should().Equal(before.PasswordHash.Salt);
        after.PasswordHash.Hash.Should().Equal(before.PasswordHash.Hash);
    }

    private static async Task FailLoginAsync(AuthenticationTestContext context, int count)
    {
        for (var index = 0; index < count; index++)
        {
            await LoginAsync(context.Service, "administrator", "wrong-password");
        }
    }

    private static Task<BootstrapAdministratorResult> BootstrapAsync(
        AuthenticationService service,
        string username,
        string password) =>
        service.BootstrapAdministratorAsync(
            username,
            password,
            TestContext.Current.CancellationToken);

    private static Task<AuthenticationResult> LoginAsync(
        AuthenticationService service,
        string username,
        string password) =>
        service.LoginAsync(username, password, TestContext.Current.CancellationToken);
}

public sealed class SessionStoreTests
{
    private const int ExpectedMaximumSessionsPerUser = 8;
    private const int ExpectedMaximumTotalSessions = 256;

    [Fact]
    public void Create_generates_unique_256_bit_tokens_and_redacts_them_from_diagnostics()
    {
        var store = CreateStore();

        var first = store.Create(Guid.NewGuid());
        var second = store.Create(Guid.NewGuid());

        first.Token.Should().NotBe(second.Token);
        Convert.FromBase64String(first.Token).Should().HaveCount(32);
        first.ToString().Should().NotContain(first.Token);
        first.ToString().Should().Contain("[REDACTED]");
    }

    [Fact]
    public void Validate_returns_user_id_and_renews_the_inactivity_deadline()
    {
        var timeProvider = new FakeTimeProvider(AuthenticationTestFactory.DefaultNow);
        var store = new SessionStore(timeProvider);
        var userId = Guid.NewGuid();
        var created = store.Create(userId);
        timeProvider.Advance(TimeSpan.FromMinutes(20));

        var validated = store.Validate(created.Token);

        validated.Succeeded.Should().BeTrue();
        validated.UserId.Should().Be(userId);
        validated.ExpiresAt.Should().Be(timeProvider.GetUtcNow().AddMinutes(30));
    }

    [Fact]
    public void Validation_persists_sliding_expiry_beyond_the_original_deadline()
    {
        var timeProvider = new FakeTimeProvider(AuthenticationTestFactory.DefaultNow);
        var store = new SessionStore(timeProvider);
        var userId = Guid.NewGuid();
        var created = store.Create(userId);
        timeProvider.Advance(TimeSpan.FromMinutes(20));
        store.Validate(created.Token).Succeeded.Should().BeTrue();
        timeProvider.Advance(TimeSpan.FromMinutes(20));

        var beyondOriginalDeadline = store.Validate(created.Token);

        beyondOriginalDeadline.Succeeded.Should().BeTrue();
        beyondOriginalDeadline.UserId.Should().Be(userId);
        beyondOriginalDeadline.ExpiresAt.Should().Be(timeProvider.GetUtcNow().AddMinutes(30));

        timeProvider.Advance(TimeSpan.FromMinutes(30));
        store.Validate(created.Token).Should().Be(SessionValidationResult.Invalid);
    }

    [Fact]
    public void Session_expires_after_thirty_minutes_without_activity()
    {
        var timeProvider = new FakeTimeProvider(AuthenticationTestFactory.DefaultNow);
        var store = new SessionStore(timeProvider);
        var created = store.Create(Guid.NewGuid());
        timeProvider.Advance(TimeSpan.FromMinutes(30));

        var result = store.Validate(created.Token);

        result.Should().Be(SessionValidationResult.Invalid);
    }

    [Fact]
    public void Validate_rejects_malformed_unknown_and_expired_tokens_with_the_same_result()
    {
        var timeProvider = new FakeTimeProvider(AuthenticationTestFactory.DefaultNow);
        var store = new SessionStore(timeProvider);
        var expired = store.Create(Guid.NewGuid());
        timeProvider.Advance(TimeSpan.FromMinutes(30));
        var unknown = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        store.Validate(null).Should().Be(SessionValidationResult.Invalid);
        store.Validate(string.Empty).Should().Be(SessionValidationResult.Invalid);
        store.Validate("not-base64").Should().Be(SessionValidationResult.Invalid);
        store.Validate(Convert.ToBase64String(new byte[31])).Should().Be(SessionValidationResult.Invalid);
        store.Validate(unknown).Should().Be(SessionValidationResult.Invalid);
        store.Validate(expired.Token).Should().Be(SessionValidationResult.Invalid);
    }

    [Fact]
    public void Revoke_removes_the_session_and_is_fail_closed_for_repeated_or_invalid_logout()
    {
        var store = CreateStore();
        var created = store.Create(Guid.NewGuid());

        store.Revoke(created.Token).Should().BeTrue();
        store.Validate(created.Token).Should().Be(SessionValidationResult.Invalid);
        store.Revoke(created.Token).Should().BeFalse();
        store.Revoke("malformed").Should().BeFalse();
        store.Revoke(null).Should().BeFalse();
    }

    [Fact]
    public void Per_user_cap_evicts_the_oldest_session_and_keeps_current_tokens_valid()
    {
        var timeProvider = new FakeTimeProvider(AuthenticationTestFactory.DefaultNow);
        var store = new SessionStore(timeProvider);
        var userId = Guid.NewGuid();
        var sessions = new List<SessionCreationResult>();
        for (var index = 0; index <= ExpectedMaximumSessionsPerUser; index++)
        {
            sessions.Add(store.Create(userId));
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        }

        store.Validate(sessions[0].Token).Should().Be(SessionValidationResult.Invalid);
        store.Validate(sessions[1].Token).Succeeded.Should().BeTrue();
        store.Validate(sessions[^1].Token).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Global_cap_evicts_the_oldest_session_across_users()
    {
        var timeProvider = new FakeTimeProvider(AuthenticationTestFactory.DefaultNow);
        var store = new SessionStore(timeProvider);
        var sessions = new List<SessionCreationResult>();
        for (var index = 0; index <= ExpectedMaximumTotalSessions; index++)
        {
            sessions.Add(store.Create(Guid.NewGuid()));
            timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        }

        store.Validate(sessions[0].Token).Should().Be(SessionValidationResult.Invalid);
        store.Validate(sessions[1].Token).Succeeded.Should().BeTrue();
        store.Validate(sessions[^1].Token).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void Abandoned_expired_sessions_do_not_consume_capacity_for_new_sessions()
    {
        var timeProvider = new FakeTimeProvider(AuthenticationTestFactory.DefaultNow);
        var store = new SessionStore(timeProvider);
        var expired = Enumerable.Range(0, ExpectedMaximumTotalSessions)
            .Select(_ => store.Create(Guid.NewGuid()))
            .ToArray();
        timeProvider.Advance(TimeSpan.FromMinutes(30));

        var replacements = Enumerable.Range(0, ExpectedMaximumTotalSessions)
            .Select(_ => store.Create(Guid.NewGuid()))
            .ToArray();

        store.Validate(expired[0].Token).Should().Be(SessionValidationResult.Invalid);
        replacements.Should().OnlyContain(session => store.Validate(session.Token).Succeeded);
    }

    private static SessionStore CreateStore() =>
        new(new FakeTimeProvider(AuthenticationTestFactory.DefaultNow));
}

public sealed class FakeTimeProviderTests
{
    [Fact]
    public void Advance_rejects_time_going_backward()
    {
        var timeProvider = new FakeTimeProvider(AuthenticationTestFactory.DefaultNow);

        var act = () => timeProvider.Advance(TimeSpan.FromTicks(-1));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
