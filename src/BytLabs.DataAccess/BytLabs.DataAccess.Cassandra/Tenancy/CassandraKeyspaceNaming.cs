using System.Text;
using System.Text.RegularExpressions;
using BytLabs.Infrastructure.Exceptions;

namespace BytLabs.DataAccess.Cassandra.Tenancy;

/// <summary>
/// Turns a tenant id into a keyspace name Cassandra accepts unquoted.
/// </summary>
public static class CassandraKeyspaceNaming
{
    /// <summary>The longest keyspace name Cassandra accepts.</summary>
    public const int MaxLength = 48;

    private static readonly Regex ValidName = new("^[a-z][a-z0-9_]*$", RegexOptions.Compiled);

    /// <summary>
    /// Builds <c>{prefix}_{tenantId}</c>: lowercased, every character outside <c>[a-z0-9]</c>
    /// replaced by <c>_</c>, runs of <c>_</c> collapsed and trimmed; <c>t_</c> is prepended when the
    /// result does not start with a letter.
    /// </summary>
    /// <example><c>("telematics", "acme-logistics")</c> → <c>telematics_acme_logistics</c>; <c>("", "3pl")</c> → <c>t_3pl</c>.</example>
    /// <exception cref="InfrastructureException">The result is empty or longer than 48 characters.</exception>
    public static string Normalize(string prefix, string tenantId)
    {
        var tenantPart = Clean(tenantId ?? string.Empty);
        if (tenantPart.Length == 0)
            throw new InfrastructureException(
                $"Tenant id '{tenantId}' has no character usable in a keyspace name; set Tenants[].Keyspace explicitly for it.");

        var prefixPart = Clean(prefix ?? string.Empty);
        var name = prefixPart.Length == 0 ? tenantPart : $"{prefixPart}_{tenantPart}";
        if (!char.IsAsciiLetterLower(name[0]))
            name = "t_" + name;

        if (name.Length > MaxLength)
            throw new InfrastructureException(
                $"Keyspace name '{name}' is longer than {MaxLength} characters; set Tenants[].Keyspace explicitly for tenant '{tenantId}'.");

        return name;
    }

    /// <summary>
    /// Checks that a keyspace name is valid as given (no rewriting).
    /// </summary>
    /// <exception cref="InfrastructureException">The name is not <c>[a-z][a-z0-9_]*</c> or is longer than 48 characters.</exception>
    public static void EnsureValid(string keyspace, string tenantId)
    {
        if (string.IsNullOrEmpty(keyspace) || keyspace.Length > MaxLength || !ValidName.IsMatch(keyspace))
            throw new InfrastructureException(
                $"Keyspace '{keyspace}' configured for tenant '{tenantId}' is invalid: it must match [a-z][a-z0-9_]* and be at most {MaxLength} characters.");
    }

    private static string Clean(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.ToLowerInvariant())
        {
            var keep = char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
            if (keep)
                sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '_')
                sb.Append('_');
        }

        return sb.ToString().Trim('_');
    }
}
