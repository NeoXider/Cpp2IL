using System.Buffers.Binary;
using System.Collections.Generic;
using LibCpp2IL;

namespace Cpp2IL.Core.Tests;

public class Post27MetadataUsageRegistrationTests
{
    [Test]
    public void Registration_AcceptsValidatedEncodedStorageAndRejectsConflictingAlias()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimpleV106Game();
        var context = app.LibCpp2IlContext;
        Assert.That(context.Metadata.MetadataVersion, Is.GreaterThanOrEqualTo(27));

        var candidates = FindEncodedMetadataUsageSlots(context, 2);
        Assert.That(candidates, Has.Count.EqualTo(2), "fixture should contain at least two distinct encoded post-v27 handles");

        const ulong syntheticAccessAddress = 0x1234_5678;
        var first = context.RegisterPost27MetadataUsage(syntheticAccessAddress, candidates[0]);
        Assert.That(first, Is.Not.Null);
        Assert.That(context.CheckForPost27GlobalAt(syntheticAccessAddress)?.Type, Is.EqualTo(first!.Type));
        Assert.That(context.CheckForPost27GlobalAt(syntheticAccessAddress)?.RawValue, Is.EqualTo(first.RawValue));

        var conflicting = context.RegisterPost27MetadataUsage(syntheticAccessAddress, candidates[1]);
        Assert.That(conflicting, Is.Null, "one native access address must never be guessed as two metadata usages");
        Assert.That(context.CheckForPost27GlobalAt(syntheticAccessAddress)?.RawValue, Is.EqualTo(first.RawValue));
    }

    private static List<ulong> FindEncodedMetadataUsageSlots(LibCpp2IlContext context, int count)
    {
        var binary = context.Binary;
        var raw = binary.GetRawBinaryContent();
        var result = new List<ulong>();
        MetadataUsage? previous = null;

        for (uint offset = 0; offset + sizeof(ulong) <= raw.Length; offset += sizeof(ulong))
        {
            var encoded = BinaryPrimitives.ReadUInt64LittleEndian(raw.Slice((int)offset, sizeof(ulong)));
            if ((encoded >> 32) != 0 || (encoded & 1) == 0
                || !binary.TryMapRawAddressToVirtual(offset, out var address))
                continue;

            var usage = MetadataUsage.DecodeMetadataUsage(encoded, address, context);
            if (usage?.IsValid != true
                || previous != null && usage.Type == previous.Type && usage.RawValue == previous.RawValue)
                continue;

            result.Add(address);
            previous = usage;
            if (result.Count == count)
                break;
        }

        return result;
    }
}
