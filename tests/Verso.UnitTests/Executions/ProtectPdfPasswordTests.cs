using System.Text.RegularExpressions;
using Verso.Application.Executions;

namespace Verso.UnitTests.Executions;

/// <summary>The passwords of the Protect PDF step: derived from a subkey, the run, the step and the loop item (ADR 0056).</summary>
public sealed class ProtectPdfPasswordTests
{
    private static readonly byte[] Subkey = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static readonly Guid Run = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public void Same_input_gives_the_same_password() =>
        Assert.Equal(ProtectPdfStep.DerivePassword(Subkey, Run, "n1", 0, 12), ProtectPdfStep.DerivePassword(Subkey, Run, "n1", 0, 12));

    [Fact]
    public void Iteration_node_and_execution_each_change_the_password()
    {
        var baseline = ProtectPdfStep.DerivePassword(Subkey, Run, "n1", 0, 12);
        Assert.NotEqual(baseline, ProtectPdfStep.DerivePassword(Subkey, Run, "n1", 1, 12));
        Assert.NotEqual(baseline, ProtectPdfStep.DerivePassword(Subkey, Run, "n2", 0, 12));
        Assert.NotEqual(baseline, ProtectPdfStep.DerivePassword(Subkey, Guid.NewGuid(), "n1", 0, 12));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(32)]
    public void Password_has_the_asked_length_and_only_alphabet_characters(int length)
    {
        var password = ProtectPdfStep.DerivePassword(Subkey, Run, "n1", 3, length);
        Assert.Equal(length, password.Length);
        Assert.All(password, c => Assert.Contains(c, ProtectPdfStep.Alphabet));
    }

    [Fact]
    public void Different_subkeys_give_different_passwords_and_key_ids()
    {
        var other = Enumerable.Range(2, 32).Select(i => (byte)i).ToArray();
        Assert.NotEqual(ProtectPdfStep.DerivePassword(Subkey, Run, "n1", 0, 12), ProtectPdfStep.DerivePassword(other, Run, "n1", 0, 12));
        Assert.NotEqual(ProtectPdfStep.KeyIdOf(Subkey), ProtectPdfStep.KeyIdOf(other));
    }

    [Fact]
    public void Key_id_is_16_lowercase_hex_and_stable()
    {
        var id = ProtectPdfStep.KeyIdOf(Subkey);
        Assert.Matches(new Regex("^[0-9a-f]{16}$"), id);
        Assert.Equal(id, ProtectPdfStep.KeyIdOf(Subkey));
    }

    [Fact]
    public void Known_answer_is_stable()
    {
        var subkey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        Assert.Equal("5duXaDYmce4j", ProtectPdfStep.DerivePassword(subkey, Run, "protect", 0, 12));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(33)]
    public void Length_outside_8_to_32_is_refused(int length) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ProtectPdfStep.DerivePassword(Subkey, Run, "n1", 0, length));

    [Fact]
    public void Distribution_uses_the_whole_alphabet()
    {
        var seen = new HashSet<char>();
        for (var i = 0; i < 2000; i++)
        {
            foreach (var c in ProtectPdfStep.DerivePassword(Subkey, Run, "n1", i, 12))
            {
                seen.Add(c);
            }
        }

        Assert.Equal(57, ProtectPdfStep.Alphabet.Length);
        Assert.Equal(ProtectPdfStep.Alphabet.Length, seen.Count);
    }
}
