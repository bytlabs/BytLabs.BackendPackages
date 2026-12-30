using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using BytLabs.DataAccess.Cassandra.Configuration;

namespace BytLabs.DataAccess.Cassandra.Test.Keyspaces;

/// <summary>
/// The Keyspaces log-in of <c>keyspaces.local.json</c>, a git-ignored file beside the test project.
/// Deliberately not a record: a generated <c>ToString</c> would print the password.
/// </summary>
public sealed class KeyspacesSettings
{
    public string Region { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    /// <summary>The settings, or <c>null</c> when the file is missing or not filled in.</summary>
    public static KeyspacesSettings? TryLoad() => TryLoadFrom(FilePath());

    public CassandraDatabaseConfiguration ToConfig(string prefix) => new()
    {
        ContactPoints = [$"cassandra.{Region}.amazonaws.com"],
        Port = 9142,
        Flavor = CassandraFlavor.Keyspaces,
        LocalDatacenter = Region,
        KeyspacePrefix = prefix,
        Tls = new CassandraTlsConfiguration { Enabled = true },
        Auth = new CassandraAuthConfiguration
        {
            Mode = CassandraAuthMode.UsernamePassword,
            Username = Username,
            Password = Password,
        },
        Consistency = "LocalQuorum",
    };

    // Read from the source folder, so the file is never copied to the build output.
    private static string FilePath([CallerFilePath] string sourceFile = "")
        => Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "keyspaces.local.json");

    private static KeyspacesSettings? TryLoadFrom(string path)
    {
        if (!File.Exists(path))
            return null;

        KeyspacesSettings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<KeyspacesSettings>(File.ReadAllText(path));
        }
        catch (JsonException)
        {
            // No inner exception: the parser's message can quote the file, which holds the password.
            throw new InvalidOperationException("keyspaces.local.json is not valid JSON.");
        }

        return settings == null
               || string.IsNullOrWhiteSpace(settings.Region)
               || string.IsNullOrWhiteSpace(settings.Username)
               || string.IsNullOrWhiteSpace(settings.Password)
            ? null
            : settings;
    }
}

/// <summary>
/// Takes the log-in and the AWS account number out of a message before it is printed or thrown.
/// A Keyspaces user name is <c>{iam-user}-at-{12-digit account}</c>, and permission errors name an ARN.
/// </summary>
public static class KeyspacesRedaction
{
    /// <summary>The error and its causes, one line each. Not masked.</summary>
    public static string Describe(Exception e)
        => $"{e.GetType().Name}: {e.Message}" + (e.InnerException == null ? string.Empty : $"\ncaused by {Describe(e.InnerException)}");

    public static string Mask(string? text, string? username, string? password)
    {
        var masked = text ?? string.Empty;
        // The user name first: once its digits are masked it would no longer be found.
        if (!string.IsNullOrEmpty(username))
            masked = masked.Replace(username, "<user>", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(password))
            masked = masked.Replace(password, "<password>", StringComparison.Ordinal);
        return Regex.Replace(masked, "[0-9]{12,}", "<account>");
    }
}
