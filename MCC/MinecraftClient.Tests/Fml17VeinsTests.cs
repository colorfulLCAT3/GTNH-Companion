using System.Text;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Tests;

public sealed class Fml17VeinsTests
{
    private static byte[] Hex(string value) => Convert.FromHexString(value.Replace(" ", ""));

    // Wire order follows VPByteBufUtils.WriteOreVeinPosition in VisualProspecting 1.5.42.
    internal static byte[] Batch(byte type = 7, string name = "ore.mix.copper", byte source = 1, byte dim = 0)
    {
        var bytes = Encoding.UTF8.GetBytes(name);
        return [type, .. Hex("00000001 000000"), dim, .. Hex("FFFFFFFE 00000004 00"), source,
            (byte)bytes.Length, .. bytes, 0, 0, 0, 0];
    }

    [Fact]
    public void ServerWorldNotificationIsNotAnOreDiscovery()
    {
        // Observed on 2.9.3: discriminator 2, one-byte length 42, 42 ASCII bytes (redacted).
        var vp = new Fml17Veins();
        Assert.True(vp.Apply([2, 42, .. Encoding.ASCII.GetBytes(new string('x', 42))]));
        Assert.True(vp.Snapshot().WorldSeen);
        Assert.Equal(0, vp.Snapshot().Total);
        Assert.Equal(0, vp.Snapshot().Catchups);
    }

    [Fact]
    public void CatchupAndLiveRemainSeparateAcrossDimensionsAndDisconnect()
    {
        var vp = new Fml17Veins();
        Assert.True(vp.Apply(Batch()));
        Assert.True(vp.Apply([2, 1, 65]));
        Assert.True(vp.Apply(Batch(1, dim: 1)));
        Assert.True(vp.Apply(Batch(1, "ore.mix.iron", source: 2)));
        Assert.True(vp.Apply(Batch(7, "ore.mix.none", dim: 2)));
        var page = vp.Snapshot();
        Assert.Equal(2, page.Total);
        Assert.Equal(2, page.Live);
        Assert.Equal(2, page.Catchups);
        var vein = Assert.Single(page.Items, v => v.Key.Dimension == 0);
        Assert.Equal((-24, 72, "ore.mix.copper", "team"), (vein.X, vein.Z, vein.Name, vein.Origin));
        Assert.Single(vp.Snapshot(1, 1).Items);
        Assert.True(vp.Apply([2, 1, 66]));
        Assert.Empty(vp.Snapshot().Items);
        vp.Reset();
        Assert.False(vp.Snapshot().WorldSeen);
    }

    [Fact]
    public void DepletionAndReactivationOnlyAffectKnownMarkers()
    {
        var vp = new Fml17Veins();
        var toggle = Hex("06 00000000 FFFFFFFE 00000004 01");
        Assert.True(vp.Apply(toggle));
        Assert.Empty(vp.Snapshot().Items);
        Assert.True(vp.Apply(Batch()));
        Assert.True(vp.Apply(toggle));
        Assert.True(vp.Snapshot().Items.Single().Depleted);
        toggle[^1] = 0;
        Assert.True(vp.Apply(toggle));
        Assert.False(vp.Snapshot().Items.Single().Depleted);
    }

    [Fact]
    public void SupportsMixedFluidAndVeinBatchWithTwoByteLength()
    {
        var vp = new Fml17Veins();
        byte[] data = [.. Batch()[..19], 0x82, 1, .. Encoding.UTF8.GetBytes(new string('v', 130)),
            0, 0, 0, 1, .. new byte[12], 3, 111, 105, 108, .. new byte[256]];
        Assert.True(vp.Apply(data));
        Assert.Equal(130, vp.Snapshot().Items.Single().Name.Length);
        Assert.True(vp.Apply([8]));
    }

    [Fact]
    public void PartialInvalidAndUnknownMessagesDoNotPublishAnyVeins()
    {
        var vp = new Fml17Veins();
        var data = Batch();
        for (int i = 0; i < data.Length; i++)
            Assert.False(vp.Apply(data.AsSpan(0, i)));
        Assert.False(vp.Apply([.. data, 1]));
        Assert.False(vp.Apply(Hex("07 7FFFFFFF")));
        Assert.False(vp.Apply([9]));
        Assert.Equal(9, vp.Snapshot().LastUnknown);
        Assert.Equal(data.Length + 2, vp.Snapshot().Invalid);
        Assert.Empty(vp.Snapshot().Items);
    }

    [Fact]
    public void SharingWaitsForFinalFragmentAndDiscardsInterruptedTransfers()
    {
        var vp = new Fml17Veins();
        byte[] first = [4, 1, 0, 0, .. Batch()[1..]];
        byte[] last = [4, 0, 1, 0, .. Batch(dim: 3)[1..]];
        Assert.True(vp.Apply(first));
        Assert.Empty(vp.Snapshot().Items);
        Assert.False(vp.Apply(last[..15]));
        Assert.False(vp.Apply(last));
        Assert.True(vp.Apply(first));
        Assert.True(vp.Apply(last));
        Assert.Equal(2, vp.Snapshot().Total);
    }
}
