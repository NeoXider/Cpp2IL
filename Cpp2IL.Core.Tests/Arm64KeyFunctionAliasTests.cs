using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Il2CppApiFunctions;
using Disarm;
using Disarm.InternalDisassembly;

namespace Cpp2IL.Core.Tests;

public class Arm64KeyFunctionAliasTests
{
    [Test]
    public void PointerToBooleanTail_SelectsIsInstInsteadOfEarlierClassInitCall()
    {
        const ulong start = 0x1000;
        const ulong classInit = 0x5000;
        const ulong isInst = 0x6000;

        var instructions = Disassemble(start,
            EncodeBranch(Arm64Mnemonic.BL, start, classInit),
            0xD503201F, // nop
            EncodeBranch(Arm64Mnemonic.BL, start + 8, isInst),
            0xF100001F, // cmp x0, #0
            0x1A9F07E0, // cset w0, ne
            0xD65F03C0); // ret

        var result = NewArm64KeyFunctionAddresses.FindPointerToBooleanCallTarget(instructions);

        Assert.That(result, Is.EqualTo(isInst));
        Assert.That(result, Is.Not.EqualTo(classInit));
    }

    [Test]
    public void PointerToBooleanTail_RejectsAmbiguousMatches()
    {
        const ulong start = 0x1000;

        var instructions = Disassemble(start,
            EncodeBranch(Arm64Mnemonic.BL, start, 0x5000),
            0xF100001F,
            0x1A9F07E0,
            EncodeBranch(Arm64Mnemonic.BL, start + 12, 0x6000),
            0xF100001F,
            0x1A9F07E0,
            0xD65F03C0);

        Assert.That(NewArm64KeyFunctionAddresses.FindPointerToBooleanCallTarget(instructions), Is.Zero);
    }

    [Test]
    public void PointerToBooleanTail_FollowsOnlyPureOneInstructionBranchThunk()
    {
        const ulong thunk = 0x1000;
        const ulong implementation = 0x2000;
        const ulong isInst = 0x6000;

        var bodies = new Dictionary<ulong, IReadOnlyList<Arm64Instruction>>
        {
            [thunk] = Disassemble(thunk, EncodeBranch(Arm64Mnemonic.B, thunk, implementation)),
            [implementation] = Disassemble(implementation,
                EncodeBranch(Arm64Mnemonic.BL, implementation, 0x5000),
                0xD503201F,
                EncodeBranch(Arm64Mnemonic.BL, implementation + 8, isInst),
                0xF100001F,
                0x1A9F07E0,
                0xD65F03C0),
        };

        var result = NewArm64KeyFunctionAddresses.FindPointerToBooleanCallTargetThroughPureBranchThunks(
            thunk,
            address => bodies[address],
            maxDepth: 4);

        Assert.That(result, Is.EqualTo(isInst));

        bodies[thunk] = Disassemble(thunk,
            0xD503201F,
            EncodeBranch(Arm64Mnemonic.B, thunk + 4, implementation));

        Assert.That(NewArm64KeyFunctionAddresses.FindPointerToBooleanCallTargetThroughPureBranchThunks(
            thunk,
            address => bodies[address],
            maxDepth: 4), Is.Zero, "setup-plus-branch wrappers must not be followed");
    }

    [Test]
    public void PureBranchAliases_IncludeBoundedBranchChainAndExcludeStoreWrapper()
    {
        const ulong start = 0x1000;
        const ulong canonical = 0x3000;

        var instructions = Disassemble(start,
            EncodeBranch(Arm64Mnemonic.B, start, canonical),
            EncodeBranch(Arm64Mnemonic.B, start + 4, start),
            0xF9000001, // str x1, [x0] -- meaningful wrapper work
            EncodeBranch(Arm64Mnemonic.B, start + 12, canonical));

        var aliases = NewArm64KeyFunctionAddresses.CollectPureBranchThunkAliases(
            instructions,
            canonical,
            new HashSet<ulong>(),
            maxDepth: 4);

        Assert.That(aliases, Is.EquivalentTo(new[] { start, start + 4 }));
        Assert.That(aliases, Does.Not.Contain(start + 8), "wrapper start must not be registered as a semantic alias");
        Assert.That(aliases, Does.Not.Contain(start + 12), "wrapper tail branch is not a function start");
    }

    [Test]
    public void PureBranchAliases_RespectDepthLimit()
    {
        const ulong start = 0x1000;
        const ulong canonical = 0x3000;

        var instructions = Disassemble(start,
            EncodeBranch(Arm64Mnemonic.B, start, canonical),
            EncodeBranch(Arm64Mnemonic.B, start + 4, start),
            EncodeBranch(Arm64Mnemonic.B, start + 8, start + 4));

        var aliases = NewArm64KeyFunctionAddresses.CollectPureBranchThunkAliases(
            instructions,
            canonical,
            new HashSet<ulong>(),
            maxDepth: 2);

        Assert.That(aliases, Is.EquivalentTo(new[] { start, start + 4 }));
    }

    [Test]
    public void RuntimeMetadataInitArguments_RecoversExactGotAndDirectHandleMaterializations()
    {
        const ulong indirectStart = 0x1826580;
        const ulong fullInitializer = 0x1AC99AC;
        var indirect = Disassemble(indirectStart,
            0x90011CE0, // adrp x0, 0x3bc2000
            0xF940D800, // ldr x0, [x0, #0x1b0]
            0x940A8D09, // bl 0x1ac99ac
            0xD65F03C0);

        var indirectResult = NewArm64KeyFunctionAddresses.CollectRuntimeMetadataInitArguments(
            indirect,
            new HashSet<ulong> { fullInitializer });

        Assert.That(indirectResult, Is.EqualTo(new[]
        {
            new NewArm64KeyFunctionAddresses.RuntimeMetadataInitArgument(0x3BC21B0, true),
        }));

        const ulong directStart = 0x184EF78;
        const ulong inlineInitializer = 0x1AC99C0;
        var direct = Disassemble(directStart,
            0xD00120C0, // adrp x0, 0x3c68000
            0x9105A000, // add x0, x0, #0x168
            0x9409EA90, // bl 0x1ac99c0
            0xD65F03C0);

        var directResult = NewArm64KeyFunctionAddresses.CollectRuntimeMetadataInitArguments(
            direct,
            new HashSet<ulong> { inlineInitializer });

        Assert.That(directResult, Is.EqualTo(new[]
        {
            new NewArm64KeyFunctionAddresses.RuntimeMetadataInitArgument(0x3C68168, false),
        }));
    }

    [Test]
    public void RuntimeMetadataInitArguments_RejectsClobberedOrUnprovenX0()
    {
        const ulong start = 0x1826580;
        const ulong initializer = 0x1AC99AC;
        var instructions = Disassemble(start,
            0x90011CE0, // adrp x0, 0x3bc2000
            0xAA0103E0, // mov x0, x1 - destroys the proven page provenance
            0xF940D800, // ldr x0, [x0, #0x1b0]
            EncodeBranch(Arm64Mnemonic.BL, start + 12, initializer),
            0xD65F03C0);

        var result = NewArm64KeyFunctionAddresses.CollectRuntimeMetadataInitArguments(
            instructions,
            new HashSet<ulong> { initializer });

        Assert.That(result, Is.Empty);
    }

    private static List<Arm64Instruction> Disassemble(ulong start, params uint[] words)
    {
        var bytes = new byte[words.Length * sizeof(uint)];
        for (var index = 0; index < words.Length; index++)
            BitConverter.GetBytes(words[index]).CopyTo(bytes, index * sizeof(uint));

        return Disassembler.Disassemble(bytes, start, new(true, true, false)).ToList();
    }

    private static uint EncodeBranch(Arm64Mnemonic mnemonic, ulong address, ulong target)
    {
        var delta = checked((long)target - (long)address);
        Assert.That(delta % 4, Is.Zero);

        var immediate = (uint)((delta / 4) & 0x03FF_FFFF);
        return mnemonic switch
        {
            Arm64Mnemonic.B => 0x1400_0000 | immediate,
            Arm64Mnemonic.BL => 0x9400_0000 | immediate,
            _ => throw new ArgumentOutOfRangeException(nameof(mnemonic)),
        };
    }
}
