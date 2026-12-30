using FluentAssertions;

namespace BytLabs.DataAccess.Cassandra.Test.Keyspaces;

/// <summary>Needs no Keyspaces, so it has no <c>Category=Keyspaces</c> trait and always runs.</summary>
public class KeyspacesRedactionTests
{
    [Fact]
    public void Mask_removes_the_user_the_password_and_any_account_number()
    {
        var message = "User checker-at-123456789012 may not use " +
                      "arn:aws:cassandra:us-east-1:999988887777:/keyspace/x with s3cr3t+pw= (CHECKER-AT-123456789012)";

        var masked = KeyspacesRedaction.Mask(message, "checker-at-123456789012", "s3cr3t+pw=");

        masked.Should().Be("User <user> may not use arn:aws:cassandra:us-east-1:<account>:/keyspace/x with <password> (<user>)");
    }

    [Fact]
    public void Mask_without_a_log_in_still_removes_account_numbers_and_keeps_shorter_numbers()
    {
        KeyspacesRedaction.Mask("account 123456789012, 1,001 rows, 7776000 s", null, "")
            .Should().Be("account <account>, 1,001 rows, 7776000 s");
    }
}
