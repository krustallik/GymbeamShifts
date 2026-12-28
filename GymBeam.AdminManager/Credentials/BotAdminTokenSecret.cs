using System.Security.Cryptography;

namespace GymBeam.AdminManager.Credentials;

/// <summary>
/// The key a bot's panel signs its login sessions with. Nobody types or sees it: the manager makes a new one
/// when a bot is created and whenever the panel login changes, which also ends the old sessions.
/// </summary>
public static class BotAdminTokenSecret
{
    public static string Create() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
}
