using Rawr.Core.Accounts;

namespace Rawr.Core.Tests;

public class AccountTests
{
    [Theory]
    [InlineData("", "secret")]
    [InlineData("   ", "secret")]
    [InlineData("games", "")]
    [InlineData(null, null)]
    public void MissingFields_AreCaughtBeforeAnyRequest(string? username, string? password) =>
        Assert.Equal(SignInError.MissingFields, AccountInput.Validate(username, password));

    [Fact]
    public void Usernames_AreTrimmed_ButPasswordsAreNot()
    {
        Assert.Equal("games", AccountInput.CleanUsername("  games "));
        Assert.Null(AccountInput.Validate("games", " "));
    }

    [Fact]
    public async Task Offline_SaysAccountsAreNotAvailableYet()
    {
        var result = await new OfflineAccountService().SignInAsync("games", "secret");

        Assert.False(result.Succeeded);
        Assert.Equal(SignInError.Unavailable, result.Error);
    }

    [Fact]
    public async Task Preview_SignsInWithTheTrimmedName()
    {
        var result = await new PreviewAccountService().SignInAsync(" games ", "secret");

        Assert.True(result.Succeeded);
        Assert.Equal("games", result.DisplayName);
    }

    [Fact]
    public async Task SigningIn_CanBeCancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OfflineAccountService().SignInAsync("games", "secret", cts.Token));
    }
}
