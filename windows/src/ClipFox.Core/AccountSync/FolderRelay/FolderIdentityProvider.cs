// LOCAL "sign-in" for the folder relay (CF-I2). There is no identity server, no password, no email verification and no
// network: the account is simply the random account id in "<chosen folder>/ClipFox Account Sync/account.cfa".
//
// * The "email" argument of the engine API is only a label here. It is ignored: never stored, never written to the folder,
//   never logged.
// * EmailVerified is always true because there is nothing to verify. Nothing is enforced server-side: anyone who can write to
//   the folder can create files in it. Trust comes ONLY from the signed roster (device approval with the safety code), not
//   from the session.
// * The first device creates the account file (create-exclusive); every later device reads it. Two devices that turn sync
//   on as "first device" at the same moment can race; the loser sees ACCOUNT_HAS_DEVICES (or a roster fork, which stops sync).
using System.Security.Cryptography;

namespace ClipFox.Core.AccountSync.FolderRelay;

public sealed class FolderIdentityProvider(FolderRelayTransport transport) : IIdentityProvider
{
    /// False for "join an existing account" flows: then a folder without an account file is refused instead of initialised.
    public bool CreateAccountIfMissing { get; set; } = true;

    public Task<AccountSession> SignInAsync(string email, CancellationToken ct = default)
    {
        var account = transport.EnsureAccount(CreateAccountIfMissing);
        return Task.FromResult(new AccountSession(account, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), EmailVerified: true));
    }
}
