using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

public class Arm64ScalarIntrinsicTests
{
    private MethodAnalysisContext _context = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        var app = TestGameLoader.LoadSimple2019Game();
        _context = app.SystemTypes.SystemObjectType.GetMethod("ToString")!;
    }

    [TestCase("81c1201e", OpCode.FloatAbs, "V1", "V12", 32)] // fabs s1, s12
    [TestCase("20c1601e", OpCode.FloatAbs, "V0", "V9", 64)]  // fabs d0, d9
    public void ScalarFabsLowersToWidthAwareIsil(string hex, OpCode expectedOpCode,
        string destination, string source, int width)
    {
        var converted = Convert(hex);

        Assert.That(converted, Has.Count.EqualTo(1));
        Assert.That(converted[0].OpCode, Is.EqualTo(expectedOpCode));
        Assert.That(converted[0].Operands[0], Is.EqualTo(new Register(null, destination)));
        Assert.That(converted[0].Operands[1], Is.EqualTo(new Register(null, source)));
        Assert.That(converted[0].Operands[2], Is.EqualTo(Imm(width)));
    }

    [TestCase("2168201e", "V1", "V1", "V0", 32)] // fmaxnm s1, s1, s0
    [TestCase("0068611e", "V0", "V0", "V1", 64)] // fmaxnm d0, d0, d1
    public void ScalarFmaxnmLowersToWidthAwareIsil(string hex, string destination,
        string left, string right, int width)
    {
        var converted = Convert(hex);

        Assert.That(converted, Has.Count.EqualTo(1));
        Assert.That(converted[0].OpCode, Is.EqualTo(OpCode.FloatMaxNumber));
        Assert.That(converted[0].Operands[0], Is.EqualTo(new Register(null, destination)));
        Assert.That(converted[0].Operands[1], Is.EqualTo(new Register(null, left)));
        Assert.That(converted[0].Operands[2], Is.EqualTo(new Register(null, right)));
        Assert.That(converted[0].Operands[3], Is.EqualTo(Imm(width)));
    }

    [Test]
    public void VectorFabsRemainsExplicitlyUnsupported()
    {
        var converted = Convert("00f8a04e"); // fabs v0.4s, v0.4s

        Assert.That(converted, Has.Count.EqualTo(1));
        Assert.That(converted[0].OpCode, Is.EqualTo(OpCode.NotImplemented));
        Assert.That(((StringLiteral)converted[0].Operands[0]).Value, Does.Contain("UNIMPLEMENTED"));
    }

    [Test]
    public void GeneratedFabsSingleClearsOnlyTheSignBit()
    {
        var implementation = BuildSingle(OpCode.FloatAbs);
        var random = new Random(0xFABB5);

        foreach (var bits in FloatBitPatterns(random, 5_000))
        {
            var value = BitConverter.Int32BitsToSingle(bits);
            var actual = BitConverter.SingleToInt32Bits(implementation(value, 0));
            Assert.That(actual, Is.EqualTo(bits & 0x7FFF_FFFF), $"input bits 0x{bits:X8}");
        }
    }

    [Test]
    public void GeneratedFabsDoubleClearsOnlyTheSignBit()
    {
        var implementation = BuildDouble(OpCode.FloatAbs);
        var random = new Random(0xD0AB5);

        foreach (var bits in DoubleBitPatterns(random, 5_000))
        {
            var value = BitConverter.Int64BitsToDouble(bits);
            var actual = BitConverter.DoubleToInt64Bits(implementation(value, 0));
            Assert.That(actual, Is.EqualTo(bits & 0x7FFF_FFFF_FFFF_FFFFL), $"input bits 0x{bits:X16}");
        }
    }

    [Test]
    public void GeneratedFmaxnmSingleMatchesMaximumNumberForRandomBitPatterns()
    {
        var implementation = BuildSingle(OpCode.FloatMaxNumber);
        var random = new Random(0xF6A1);
        var patterns = FloatBitPatterns(random, 10_000).ToArray();

        for (var i = 0; i < patterns.Length; i += 2)
        {
            var left = BitConverter.Int32BitsToSingle(patterns[i]);
            var right = BitConverter.Int32BitsToSingle(patterns[i + 1]);
            var expected = MaxNumber(left, right);
            var actual = implementation(left, right);
            Assert.That(BitConverter.SingleToInt32Bits(actual), Is.EqualTo(BitConverter.SingleToInt32Bits(expected)),
                $"left=0x{patterns[i]:X8}, right=0x{patterns[i + 1]:X8}");
        }
    }

    [Test]
    public void GeneratedFmaxnmDoubleMatchesMaximumNumberForRandomBitPatterns()
    {
        var implementation = BuildDouble(OpCode.FloatMaxNumber);
        var random = new Random(0xD6A1);
        var patterns = DoubleBitPatterns(random, 10_000).ToArray();

        for (var i = 0; i < patterns.Length; i += 2)
        {
            var left = BitConverter.Int64BitsToDouble(patterns[i]);
            var right = BitConverter.Int64BitsToDouble(patterns[i + 1]);
            var expected = MaxNumber(left, right);
            var actual = implementation(left, right);
            Assert.That(BitConverter.DoubleToInt64Bits(actual), Is.EqualTo(BitConverter.DoubleToInt64Bits(expected)),
                $"left=0x{patterns[i]:X16}, right=0x{patterns[i + 1]:X16}");
        }
    }

    private List<Instruction> Convert(string hex)
    {
        var bytes = System.Convert.FromHexString(hex);
        var native = Disassembler.Disassemble(bytes, 0, new Disassembler.Options(true, true, false)).ToList();
        Assert.That(native, Has.Count.EqualTo(1));
        return new NewArmV8InstructionSet().GetIsilFromInstruction(native[0], _context);
    }

    private static Func<float, float, float> BuildSingle(OpCode opCode) =>
        (Func<float, float, float>)BuildGeneratedMethod(opCode, isDouble: false);

    private static Func<double, double, double> BuildDouble(OpCode opCode) =>
        (Func<double, double, double>)BuildGeneratedMethod(opCode, isDouble: true);

    private static Delegate BuildGeneratedMethod(OpCode opCode, bool isDouble)
    {
        var assemblyName = "Arm64IntrinsicProperty_" + Guid.NewGuid().ToString("N");
        var assembly = new AssemblyDefinition(assemblyName, new Version(1, 0, 0, 0));
        var module = new ModuleDefinition(assemblyName + ".dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        assembly.Modules.Add(module);
        var type = new TypeDefinition("Cpp2IL.Core.Tests.Generated", "IntrinsicHost",
            AsmTypeAttributes.Public | AsmTypeAttributes.Abstract | AsmTypeAttributes.Sealed);
        type.BaseType = module.CorLibTypeFactory.Object.ToTypeDefOrRef();
        module.TopLevelTypes.Add(type);

        var valueSignature = isDouble ? module.CorLibTypeFactory.Double : module.CorLibTypeFactory.Single;
        var method = new MethodDefinition("Intrinsic", AsmMethodAttributes.Public | AsmMethodAttributes.Static,
            MethodSignature.CreateStatic(valueSignature, [valueSignature, valueSignature]));
        method.ParameterDefinitions.Add(new ParameterDefinition(1, "left", (AsmParameterAttributes)0));
        method.ParameterDefinitions.Add(new ParameterDefinition(2, "right", (AsmParameterAttributes)0));
        type.Methods.Add(method);
        method.CilMethodBody = new CilMethodBody { InitializeLocals = false };
        var instructions = method.CilMethodBody.Instructions;

        void LoadLeft() => instructions.Add(CilOpCodes.Ldarg_0);
        void LoadRight() => instructions.Add(CilOpCodes.Ldarg_1);
        static void LeaveOnStack() { }

        if (opCode == OpCode.FloatAbs)
            IlGenerator.EmitFloatAbsCore(instructions, module.CorLibTypeFactory, isDouble, LoadLeft, LeaveOnStack);
        else
            IlGenerator.EmitFloatMaxNumberCore(instructions, module.CorLibTypeFactory, isDouble, LoadLeft, LoadRight, LeaveOnStack);
        instructions.Add(CilOpCodes.Ret);

        using var stream = new MemoryStream();
        assembly.WriteManifest(stream, new ManagedPEImageBuilder(ThrowErrorListener.Instance));
        var loaded = Assembly.Load(stream.ToArray());
        var generated = loaded.GetType("Cpp2IL.Core.Tests.Generated.IntrinsicHost")!.GetMethod("Intrinsic")!;
        var delegateType = isDouble ? typeof(Func<double, double, double>) : typeof(Func<float, float, float>);
        return generated.CreateDelegate(delegateType);
    }

    private static IEnumerable<int> FloatBitPatterns(Random random, int count)
    {
        int[] boundaries =
        [
            0x0000_0000, unchecked((int)0x8000_0000), 0x7F80_0000, unchecked((int)0xFF80_0000),
            0x7FC0_0001, unchecked((int)0xFFC0_0001), 0x0000_0001, unchecked((int)0x8000_0001),
            0x7F7F_FFFF, unchecked((int)0xFF7F_FFFF),
        ];
        foreach (var value in boundaries)
            yield return value;
        for (var i = boundaries.Length; i < count; i++)
            yield return random.Next(int.MinValue, int.MaxValue);
    }

    private static IEnumerable<long> DoubleBitPatterns(Random random, int count)
    {
        long[] boundaries =
        [
            0x0000_0000_0000_0000, unchecked((long)0x8000_0000_0000_0000),
            0x7FF0_0000_0000_0000, unchecked((long)0xFFF0_0000_0000_0000),
            0x7FF8_0000_0000_0001, unchecked((long)0xFFF8_0000_0000_0001),
            0x0000_0000_0000_0001, unchecked((long)0x8000_0000_0000_0001),
            0x7FEF_FFFF_FFFF_FFFF, unchecked((long)0xFFEF_FFFF_FFFF_FFFF),
        ];
        foreach (var value in boundaries)
            yield return value;
        for (var i = boundaries.Length; i < count; i++)
            yield return random.NextInt64(long.MinValue, long.MaxValue);
    }

    private static float MaxNumber(float left, float right)
    {
        if (float.IsNaN(left))
            return right;
        if (float.IsNaN(right))
            return left;
        if (left != right)
            return right < left ? left : right;
        return float.IsNegative(right) ? left : right;
    }

    private static double MaxNumber(double left, double right)
    {
        if (double.IsNaN(left))
            return right;
        if (double.IsNaN(right))
            return left;
        if (left != right)
            return right < left ? left : right;
        return double.IsNegative(right) ? left : right;
    }
}
