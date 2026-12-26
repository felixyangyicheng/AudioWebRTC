namespace WowzaSample.Models;

/// <summary>A user connected to the signaling hub.</summary>
public class User
{
    public string Username { get; set; } = string.Empty;

    public string ConnectionId { get; set; } = string.Empty;

    /// <summary>Server-computed flag: true while this user is in an active UserCall.</summary>
    public bool InCall { get; set; }

    /// <summary>N9: lobby room; users only see and dial members of their own room.</summary>
    public string Room { get; set; } = "Main";
}

/// <summary>An active call between (two or more) users.</summary>
public class UserCall
{
    public List<User> Users { get; set; } = new();

    /// <summary>CDR: when the call was established (server clock, UTC).</summary>
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A pending call invitation from Caller to Callee.</summary>
public class CallOffer
{
    public User Caller { get; set; } = new();

    public User Callee { get; set; } = new();
}
