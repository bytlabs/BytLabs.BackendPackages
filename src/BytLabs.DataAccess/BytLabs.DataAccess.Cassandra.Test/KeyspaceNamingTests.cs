using System.Security.Cryptography;
using System.Text;
using BytLabs.DataAccess.Cassandra.Tenancy;
using BytLabs.Infrastructure.Exceptions;
using FluentAssertions;

namespace BytLabs.DataAccess.Cassandra.Test;

public class KeyspaceNamingTests
{
    [Theory]
    [InlineData("mstemplate", "Test", "mstemplate_test")]
    [InlineData("mstemplate", "default", "mstemplate_default")]
    [InlineData("telematics", "acme-logistics", "telematics_acme_logistics")]
    [InlineData("telematics", "Swift Freight", "telematics_swift_freight")]
    [InlineData("telematics", "3pl--north", "telematics_3pl_north")]
    [InlineData("", "3pl", "t_3pl")]
    public void Normalize_produces_valid_keyspace(string prefix, string tenant, string expected)
        => CassandraKeyspaceNaming.Normalize(prefix, tenant).Should().Be(expected);

    [Fact]
    public void Normalize_over_48_chars_throws_and_names_tenant()
        => FluentActions.Invoking(() => CassandraKeyspaceNaming.Normalize(new string('p', 40), "tenant1234"))
            .Should().Throw<InfrastructureException>().WithMessage("*tenant1234*Tenants[].Keyspace*");

    [Fact]
    public void Normalize_tenant_with_no_valid_characters_throws()
        => FluentActions.Invoking(() => CassandraKeyspaceNaming.Normalize("p", "---"))
            .Should().Throw<InfrastructureException>().WithMessage("*'---'*");

    [Theory]
    [InlineData("telematics", "acme", "telematics_acme")]      // unchanged key: the plain name
    [InlineData("telematics", "a_b", "telematics_a_b")]
    public void Unlisted_plain_key_keeps_the_plain_name(string prefix, string tenant, string expected)
        => CassandraKeyspaceNaming.ForUnlisted(prefix, tenant).Should().Be(expected);

    [Theory]
    [InlineData("a-b", "a_b")]
    [InlineData("Acme", "acme")]
    [InlineData("a--b", "a-b")]
    public void Unlisted_keys_never_share_a_keyspace(string one, string other)
        => CassandraKeyspaceNaming.ForUnlisted("telematics", one).Should().NotBe(CassandraKeyspaceNaming.ForUnlisted("telematics", other));

    [Fact]
    public void Unlisted_changed_key_gets_the_hash_of_the_exact_key()
        => CassandraKeyspaceNaming.ForUnlisted("telematics", "a-b").Should().MatchRegex("^telematics_a_b_[0-9a-f]{16}$")
            .And.Be("telematics_a_b_" + Hash("a-b"));

    [Theory]
    [InlineData("telematics", 60)]
    [InlineData("", 60)]
    [InlineData("telematics", 38)] // the plain name is 49 characters
    public void Unlisted_long_name_is_cut_to_48_with_the_hash(string prefix, int length)
    {
        var key = new string('7', length);

        CassandraKeyspaceNaming.ForUnlisted(prefix, key).Should().HaveLength(48).And.EndWith("_" + Hash(key))
            .And.StartWith(prefix.Length == 0 ? "t_7" : "telematics_7");
    }

    [Fact]
    public void Unlisted_cut_name_has_no_doubled_underscore()
        => CassandraKeyspaceNaming.ForUnlisted("p", new string('a', 28) + "-tail-of-the-key").Should().NotContain("__");

    [Fact]
    public void Unlisted_key_with_no_valid_characters_is_the_prefix_and_the_hash()
        => CassandraKeyspaceNaming.ForUnlisted("telematics", "---").Should().Be("telematics_" + Hash("---"));

    [Fact]
    public void Unlisted_key_with_no_valid_characters_and_no_prefix_starts_with_a_letter()
        => CassandraKeyspaceNaming.ForUnlisted("", "---").Should().Be("t_" + Hash("---"));

    [Fact]
    public void Unlisted_same_key_always_gives_the_same_name()
        => CassandraKeyspaceNaming.ForUnlisted("telematics", "Acme Co").Should().Be(CassandraKeyspaceNaming.ForUnlisted("telematics", "Acme Co"));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Unlisted_blank_key_throws(string key)
        => FluentActions.Invoking(() => CassandraKeyspaceNaming.ForUnlisted("telematics", key))
            .Should().Throw<InfrastructureException>();

    [Theory]
    [InlineData("telematics")]
    [InlineData("")]
    public void Unlisted_key_that_spells_another_keys_name_does_not_share_it(string prefix)
    {
        foreach (var key in new[] { "a-b", "---", new string('k', 60) })
        {
            var name = CassandraKeyspaceNaming.ForUnlisted(prefix, key);
            var spelled = prefix.Length == 0 ? name : name[(prefix.Length + 1)..];

            CassandraKeyspaceNaming.ForUnlisted(prefix, spelled).Should().NotBe(name);
        }
    }

    [Fact]
    public void Unlisted_key_that_needs_t_in_front_does_not_share_with_the_key_that_spells_it()
    {
        CassandraKeyspaceNaming.ForUnlisted("", "3pl").Should().Be("t_3pl_" + Hash("3pl"));
        CassandraKeyspaceNaming.ForUnlisted("", "t_3pl").Should().Be("t_3pl");
    }

    [Fact]
    public void Unlisted_key_with_an_unpaired_surrogate_throws()
    {
        // Built here: test data with half a character does not survive xUnit's serialisation.
        foreach (var key in new[] { "a\uD800", "a\uDC00", "\uDC00\uD800" })
            FluentActions.Invoking(() => CassandraKeyspaceNaming.ForUnlisted("telematics", key))
                .Should().Throw<InfrastructureException>().WithMessage("*surrogate*");
    }

    [Fact]
    public void Unlisted_key_with_a_paired_surrogate_gets_a_name()
        => CassandraKeyspaceNaming.ForUnlisted("telematics", "a\U0001F69A").Should().Be("telematics_a_" + Hash("a\U0001F69A"));

    private static string Hash(string key)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
}
