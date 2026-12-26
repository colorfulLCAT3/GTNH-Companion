using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using MinecraftClient.Protocol.Handlers.Forge;

namespace MinecraftClient.Tests;

public class Fml17SmelteryTests
{
    [Fact]
    public void BuildSelectFluidPayload_EncodesExact22ByteSmelteryPacket()
    {
        byte[] payload = Fml17Smeltery.BuildSelectFluidPayload(
            dimension: 0, x: 545, y: 92, z: -228, fluidId: 42, shiftPressed: false);

        Assert.Equal(22, payload.Length);
        Assert.Equal(13, payload[0]); // SmelteryPacket discriminator verified via PacketPipeline sort
        Assert.Equal(0, BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(1, 4)));
        Assert.Equal(545, BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(5, 4)));
        Assert.Equal(92, BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(9, 4)));
        Assert.Equal(-228, BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(13, 4)));
        Assert.Equal(0, payload[17]);
        Assert.Equal(42, BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(18, 4)));
    }

    [Fact]
    public void TryParseLegacyS35_ParsesSmelteryLiquidsList()
    {
        // Construct minimal NBT compound: { id: "Smeltery", Liquids: [ { FluidName: "lava", Amount: 1990 }, { FluidName: "brass.molten", Amount: 288 } ] }
        using var nbtBuf = new MemoryStream();
        void WriteU16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); nbtBuf.Write(b); }
        void WriteI32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); nbtBuf.Write(b); }
        void WriteUtf(string s) { var bytes = Encoding.UTF8.GetBytes(s); WriteU16((ushort)bytes.Length); nbtBuf.Write(bytes); }

        nbtBuf.WriteByte(10); WriteUtf(""); // root compound
        nbtBuf.WriteByte(8); WriteUtf("id"); WriteUtf("Smeltery");
        nbtBuf.WriteByte(9); WriteUtf("Liquids"); nbtBuf.WriteByte(10); WriteI32(2);

        nbtBuf.WriteByte(8); WriteUtf("FluidName"); WriteUtf("lava");
        nbtBuf.WriteByte(3); WriteUtf("Amount"); WriteI32(1990);
        nbtBuf.WriteByte(0);

        nbtBuf.WriteByte(8); WriteUtf("FluidName"); WriteUtf("brass.molten");
        nbtBuf.WriteByte(3); WriteUtf("Amount"); WriteI32(288);
        nbtBuf.WriteByte(0);

        nbtBuf.WriteByte(0); // end root

        byte[] gz;
        using (var gzOut = new MemoryStream())
        {
            using (var gzip = new GZipStream(gzOut, CompressionLevel.Fastest, leaveOpen: true))
                gzip.Write(nbtBuf.ToArray());
            gz = gzOut.ToArray();
        }

        byte[] s35 = new byte[13 + gz.Length];
        BinaryPrimitives.WriteInt32BigEndian(s35.AsSpan(0, 4), 545);
        BinaryPrimitives.WriteInt16BigEndian(s35.AsSpan(4, 2), 92);
        BinaryPrimitives.WriteInt32BigEndian(s35.AsSpan(6, 4), -228);
        s35[10] = 1;
        BinaryPrimitives.WriteInt16BigEndian(s35.AsSpan(11, 2), (short)gz.Length);
        gz.CopyTo(s35, 13);

        bool ok = Fml17Smeltery.TryParseLegacyS35(s35, out var snap);
        Assert.True(ok);
        Assert.NotNull(snap);
        Assert.Equal(545, snap!.X);
        Assert.Equal(92, snap.Y);
        Assert.Equal(-228, snap.Z);
        Assert.Equal("Smeltery", snap.Id);
        Assert.Equal(2, snap.Liquids.Count);
        Assert.Equal("lava", snap.Liquids[0].FluidName);
        Assert.Equal(1990, snap.Liquids[0].Amount);
        Assert.Equal("brass.molten", snap.Liquids[1].FluidName);
        Assert.Equal(288, snap.Liquids[1].Amount);
    }
}
