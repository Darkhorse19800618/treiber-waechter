using System.Buffers.Binary;
using System.Security.Cryptography;
using TreiberWaechter.Core;
using Xunit;

namespace TreiberWaechter.Core.Tests;

public class DriverBlocklistTests
{
    /// <summary>Kleinste 64-Bit-Programmdatei mit Prüfsummenfeld und angehängter „Signatur“.</summary>
    private static byte[] Pe(byte body = 1, uint checksum = 0, byte signature = 9)
    {
        var pe = new byte[1024];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C), 0x80);
        pe[0x80] = (byte)'P'; pe[0x81] = (byte)'E';
        const int optional = 0x80 + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(optional), 0x20B);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(optional + 64), checksum);
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(optional + 144), 960);
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(optional + 148), 64);
        pe[600] = body;
        pe.AsSpan(960).Fill(signature);
        return pe;
    }

    private static DriverBlocklist List(string hash) => DriverBlocklist.Parse($"""
        <SiPolicy xmlns="urn:schemas-microsoft-com:sipolicy"><FileRules>
          <Allow ID="A" FileName="*" />
          <Deny ID="D1" Hash="{hash}" />
          <Deny ID="D2" FileName="amp.sys" MinimumFileVersion="0.0.0.0" MaximumFileVersion="5.4.11.1" />
          <FileAttrib ID="F1" FileName="RTCore64.sys" MinimumFileVersion="4.0.0.0" />
        </FileRules></SiPolicy>
        """);

    [Fact]
    public void Hash_ignores_checksum_and_signature_but_not_content()
    {
        var pe = Pe();
        var manual = pe[..(0x98 + 64)].Concat(pe[(0x98 + 68)..(0x98 + 144)]).Concat(pe[(0x98 + 152)..960]).ToArray();
        var list = List(Convert.ToHexString(SHA256.HashData(manual)));
        Assert.NotNull(list.Check("x.sys", Pe(), null, new Version(1, 0, 0, 0)));
        Assert.NotNull(list.Check("x.sys", Pe(checksum: 77, signature: 3), null, new Version(1, 0, 0, 0)));
        Assert.Null(list.Check("x.sys", Pe(body: 2), null, new Version(1, 0, 0, 0)));
    }

    [Fact]
    public void Name_rules_respect_version_range_and_original_name()
    {
        var list = List(new string('A', 64));
        Assert.NotNull(list.Check("amp.sys", Pe(), null, new Version(5, 4, 11, 1)));
        Assert.Null(list.Check("amp.sys", Pe(), null, new Version(5, 4, 11, 2)));
        Assert.NotNull(list.Check("umbenannt.sys", Pe(), "RTCore64.sys", new Version(9, 0, 0, 0)));
        Assert.Null(list.Check("RTCore64.sys", Pe(), null, new Version(3, 0, 0, 0)));
        Assert.NotNull(list.Check("amp.sys", Pe(), null, null));
    }

    [Fact]
    public void Broken_list_is_rejected() => Assert.Throws<InvalidDataException>(() => DriverBlocklist.Parse("<SiPolicy/>"));

    [Fact]
    public void Garbage_file_does_not_crash()
    {
        Assert.Empty(DriverBlocklist.AuthenticodeHashes([1, 2, 3]));
        var pe = Pe();
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C), int.MaxValue);
        Assert.Empty(DriverBlocklist.AuthenticodeHashes(pe));
    }
}
