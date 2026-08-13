using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using AsmResolver;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Builder;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using Cpp2IL.Core.InstructionSets;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Disarm;
using Disarm.InternalDisassembly;
using AsmMethodAttributes = AsmResolver.PE.DotNet.Metadata.Tables.MethodAttributes;
using AsmParameterAttributes = AsmResolver.PE.DotNet.Metadata.Tables.ParameterAttributes;
using AsmTypeAttributes = AsmResolver.PE.DotNet.Metadata.Tables.TypeAttributes;

namespace Cpp2IL.Core.Tests.Isil;

public class Arm64MultiplyHighTests
{
    private MethodAnalysisContext _context = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2019Game();
        _context = app.SystemTypes.SystemObjectType.GetMethod("ToString")!;
    }

    [TestCase("207cc29b", OpCode.UnsignedMultiplyHigh)] // umulh x0, x1, x2
    [TestCase("207c429b", OpCode.SignedMultiplyHigh)]   // smulh x0, x1, x2
    public void Arm64InstructionLowersToDedicatedIsil(string hex, OpCode expected)
    {
        var bytes = Convert.FromHexString(hex);
        var native = Disassembler.Disassemble(bytes, 0, new Disassembler.Options(true, true, false)).ToList();
        Assert.That(native, Has.Count.EqualTo(1));

        var converted = new NewArmV8InstructionSet().GetIsilFromInstruction(native[0], _context);

        Assert.That(converted, Has.Count.EqualTo(1));
        Assert.That(converted[0].OpCode, Is.EqualTo(expected));
        Assert.That(converted[0].Operands[0], Is.EqualTo(new Register(null, "X0")));
        Assert.That(converted[0].Operands[1], Is.EqualTo(new Register(null, "X1")));
        Assert.That(converted[0].Operands[2], Is.EqualTo(new Register(null, "X2")));
    }

    [Test]
    public void GeneratedUnsignedMultiplyHighMatchesBigIntegerOracle()
    {
        var implementation = BuildUnsigned();
        var random = new Random(0x554D554C);

        foreach (var (left, right) in UnsignedCases(random, 20_000))
        {
            var expected = (ulong)((new BigInteger(left) * right) >> 64);
            var actual = implementation(left, right);
            Assert.That(actual, Is.EqualTo(expected), $"left=0x{left:X16}, right=0x{right:X16}");
            Assert.That(MultiplyHighMath.Unsigned(left, right), Is.EqualTo(expected),
                $"constant-fold oracle left=0x{left:X16}, right=0x{right:X16}");
        }
    }

    [Test]
    public void GeneratedSignedMultiplyHighMatchesBigIntegerOracle()
    {
        var implementation = BuildSigned();
        var random = new Random(0x534D554C);

        foreach (var (left, right) in SignedCases(random, 20_000))
        {
            var expected = (long)((new BigInteger(left) * right) >> 64);
            var actual = implementation(left, right);
            Assert.That(actual, Is.EqualTo(expected), $"left={left} (0x{left:X16}), right={right} (0x{right:X16})");
            Assert.That(MultiplyHighMath.Signed(left, right), Is.EqualTo(expected),
                $"constant-fold oracle left={left} (0x{left:X16}), right={right} (0x{right:X16})");
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void GeneratedCilUsesOnlyPortableIntegerOperations(bool signed)
    {
        var (_, opCodes) = BuildGeneratedMethod(signed);

        Assert.That(opCodes, Does.Not.Contain(CilOpCodes.Call));
        Assert.That(opCodes, Does.Not.Contain(CilOpCodes.Conv_R4));
        Assert.That(opCodes, Does.Not.Contain(CilOpCodes.Conv_R8));
        Assert.That(opCodes, Does.Contain(CilOpCodes.Mul));
        Assert.That(opCodes, Does.Contain(CilOpCodes.Shr_Un));
    }

    private static Func<ulong, ulong, ulong> BuildUnsigned() =>
        (Func<ulong, ulong, ulong>)BuildGeneratedMethod(signed: false).Implementation;

    private static Func<long, long, long> BuildSigned() =>
        (Func<long, long, long>)BuildGeneratedMethod(signed: true).Implementation;

    private static (Delegate Implementation, IReadOnlyList<CilOpCode> OpCodes) BuildGeneratedMethod(bool signed)
    {
        var assemblyName = "Arm64MultiplyHighProperty_" + Guid.NewGuid().ToString("N");
        var assembly = new AssemblyDefinition(assemblyName, new Version(1, 0, 0, 0));
        var module = new ModuleDefinition(assemblyName + ".dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        assembly.Modules.Add(module);
        var type = new TypeDefinition("Cpp2IL.Core.Tests.Generated", "MultiplyHighHost",
            AsmTypeAttributes.Public | AsmTypeAttributes.Abstract | AsmTypeAttributes.Sealed);
        type.BaseType = module.CorLibTypeFactory.Object.ToTypeDefOrRef();
        module.TopLevelTypes.Add(type);

        var valueType = signed ? module.CorLibTypeFactory.Int64 : module.CorLibTypeFactory.UInt64;
        var method = new MethodDefinition("MultiplyHigh", AsmMethodAttributes.Public | AsmMethodAttributes.Static,
            MethodSignature.CreateStatic(valueType, [valueType, valueType]));
        method.ParameterDefinitions.Add(new ParameterDefinition(1, "left", (AsmParameterAttributes)0));
        method.ParameterDefinitions.Add(new ParameterDefinition(2, "right", (AsmParameterAttributes)0));
        type.Methods.Add(method);
        method.CilMethodBody = new CilMethodBody { InitializeLocals = true };
        var instructions = method.CilMethodBody.Instructions;

        void LoadLeft() => instructions.Add(CilOpCodes.Ldarg_0);
        void LoadRight() => instructions.Add(CilOpCodes.Ldarg_1);
        static void LeaveOnStack() { }

        IlGenerator.EmitMultiplyHighCore(instructions, module.CorLibTypeFactory, signed,
            LoadLeft, LoadRight, LeaveOnStack);
        instructions.Add(CilOpCodes.Ret);
        var opCodes = instructions.Select(instruction => instruction.OpCode).ToArray();

        using var stream = new MemoryStream();
        assembly.WriteManifest(stream, new ManagedPEImageBuilder(ThrowErrorListener.Instance));
        var loaded = Assembly.Load(stream.ToArray());
        var generated = loaded.GetType("Cpp2IL.Core.Tests.Generated.MultiplyHighHost")!.GetMethod("MultiplyHigh")!;
        var delegateType = signed ? typeof(Func<long, long, long>) : typeof(Func<ulong, ulong, ulong>);
        return (generated.CreateDelegate(delegateType), opCodes);
    }

    private static IEnumerable<(ulong Left, ulong Right)> UnsignedCases(Random random, int randomCount)
    {
        ulong[] edges =
        [
            0, 1, 2, uint.MaxValue, 1UL << 32, (1UL << 32) + 1,
            1UL << 63, (1UL << 63) - 1, ulong.MaxValue - 1, ulong.MaxValue,
        ];
        foreach (var left in edges)
        foreach (var right in edges)
            yield return (left, right);

        for (var i = 0; i < randomCount; i++)
            yield return (unchecked((ulong)random.NextInt64()), unchecked((ulong)random.NextInt64()));
    }

    private static IEnumerable<(long Left, long Right)> SignedCases(Random random, int randomCount)
    {
        long[] edges =
        [
            0, 1, -1, 2, -2, int.MaxValue, int.MinValue,
            1L << 32, -(1L << 32), long.MaxValue, long.MinValue, long.MinValue + 1,
        ];
        foreach (var left in edges)
        foreach (var right in edges)
            yield return (left, right);

        for (var i = 0; i < randomCount; i++)
            yield return (random.NextInt64(long.MinValue, long.MaxValue), random.NextInt64(long.MinValue, long.MaxValue));
    }
}
