using DsControl.Contracts;
using DsControl.Desktop.Tests.Support;
using DsControl.Desktop.ViewModels;
using FluentAssertions;

namespace DsControl.Desktop.Tests.ViewModels;

public sealed class LoginViewModelTests
{
    [Fact]
    public async Task First_bootstrap_creates_administrator_and_keeps_session_only_in_memory()
    {
        var rpc = new RecordingRpc();
        var session = new SessionContext();
        var authenticated = 0;
        var vm = new LoginViewModel(
            rpc,
            session,
            administratorExists: false,
            () =>
            {
                authenticated++;
                return Task.CompletedTask;
            });
        vm.Username = "administrator";

        await vm.SubmitAsync("one-time-password");

        vm.IsCreateAdministrator.Should().BeTrue();
        rpc.CreateRequests.Should().ContainSingle().Which.Password
            .Should().Be("one-time-password");
        rpc.LoginRequests.Should().BeEmpty();
        session.IsAuthenticated.Should().BeTrue();
        session.ToString().Should().NotContain("test-session-token");
        authenticated.Should().Be(1);
        typeof(LoginViewModel).GetProperties()
            .Should().NotContain(property => property.Name.Contains("Password", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Existing_administrator_uses_normal_login()
    {
        var rpc = new RecordingRpc();
        var session = new SessionContext();
        var vm = new LoginViewModel(
            rpc,
            session,
            administratorExists: true,
            () => Task.CompletedTask)
        {
            Username = "operator",
        };

        await vm.SubmitAsync("login-password");

        vm.IsCreateAdministrator.Should().BeFalse();
        rpc.LoginRequests.Should().ContainSingle().Which.Username.Should().Be("operator");
        rpc.CreateRequests.Should().BeEmpty();
        session.IsAuthenticated.Should().BeTrue();
    }

    [Fact]
    public async Task Failed_authentication_does_not_store_session_or_expose_inputs()
    {
        var rpc = new RecordingRpc
        {
            LoginResponse = new LoginResponse(false, null, null, "INVALID_CREDENTIALS"),
        };
        var session = new SessionContext();
        var vm = new LoginViewModel(
            rpc,
            session,
            administratorExists: true,
            () => throw new InvalidOperationException("must not route"))
        {
            Username = "operator",
        };

        await vm.SubmitAsync("incorrect-secret");

        session.IsAuthenticated.Should().BeFalse();
        vm.ErrorMessage.Should().Be("用户名或密码错误。");
        vm.ErrorMessage.Should().NotContain("incorrect-secret");
        vm.ErrorMessage.Should().NotContain("INVALID_CREDENTIALS");
    }

    [Fact]
    public void Create_administrator_flags_missing_bootstrap_token_upfront()
    {
        var vm = new LoginViewModel(
            new RecordingRpc(),
            new SessionContext(),
            administratorExists: false,
            () => Task.CompletedTask,
            readBootstrapToken: () => null);

        vm.IsBootstrapTokenMissing.Should().BeTrue();
        vm.Subtitle.Should().Contain("以管理员身份运行");
    }
}
