using System;
using System.Collections.Generic;
using System.Linq;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using AsmFieldAttributes = AsmResolver.PE.DotNet.Metadata.Tables.FieldAttributes;
using AsmMethodAttributes = AsmResolver.PE.DotNet.Metadata.Tables.MethodAttributes;
using AsmTypeAttributes = AsmResolver.PE.DotNet.Metadata.Tables.TypeAttributes;
using ReflectionFieldAttributes = System.Reflection.FieldAttributes;
using ReflectionMethodAttributes = System.Reflection.MethodAttributes;
using ReflectionTypeAttributes = System.Reflection.TypeAttributes;

namespace Cpp2IL.Core.Tests;

public class NestedFieldIlGeneratorTests
{
    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2019Game();
    }

    [Test]
    public void GenerateIl_LoadsNestedValueTypeFieldThroughManagedAddress()
    {
        var fixture = CreateFixture("Load", returnByReference: false);
        fixture.Context.ControlFlowGraph = Graph(new Instruction(0, OpCode.Return, fixture.Reference));

        IlGenerator.GenerateIl(fixture.Context, fixture.Method);

        Assert.That(OpCodes(fixture.Method), Is.EqualTo(new[]
        {
            CilOpCodes.Ldarg_0,
            CilOpCodes.Ldflda,
            CilOpCodes.Ldfld,
            CilOpCodes.Ret,
        }));
    }

    [Test]
    public void GenerateIl_StoresNestedValueTypeFieldWithoutMutatingACopy()
    {
        var fixture = CreateFixture("Store", returnByReference: false, returnsVoid: true);
        fixture.Context.ControlFlowGraph = Graph(
            new Instruction(0, OpCode.Move, fixture.Reference, new Immediate(7)),
            new Instruction(1, OpCode.Return));

        IlGenerator.GenerateIl(fixture.Context, fixture.Method);

        Assert.That(OpCodes(fixture.Method), Is.EqualTo(new[]
        {
            CilOpCodes.Ldarg_0,
            CilOpCodes.Ldflda,
            CilOpCodes.Ldc_I4,
            CilOpCodes.Stfld,
            CilOpCodes.Ret,
        }));
        Assert.That(fixture.Method.CilMethodBody!.Instructions[2].Operand, Is.EqualTo(7));
    }

    [Test]
    public void GenerateIl_TakesAddressOfNestedValueTypeField()
    {
        var fixture = CreateFixture("Address", returnByReference: true);
        fixture.Context.ControlFlowGraph = Graph(new Instruction(0, OpCode.Return, new AddressOf(fixture.Reference)));

        IlGenerator.GenerateIl(fixture.Context, fixture.Method);

        Assert.That(OpCodes(fixture.Method), Is.EqualTo(new[]
        {
            CilOpCodes.Ldarg_0,
            CilOpCodes.Ldflda,
            CilOpCodes.Ldflda,
            CilOpCodes.Ret,
        }));
    }

    private static Fixture CreateFixture(string methodName, bool returnByReference, bool returnsVoid = false)
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var assembly = app.Assemblies[0];
        var systemValueType = app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.ValueType")!;
        var snapshotContext = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            "SnapshotForIl",
            systemValueType,
            ReflectionTypeAttributes.Public | ReflectionTypeAttributes.Sealed | ReflectionTypeAttributes.SequentialLayout);
        var ownerContext = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            "BalanceTopUpModelForIl",
            app.SystemTypes.SystemObjectType,
            ReflectionTypeAttributes.Public | ReflectionTypeAttributes.Class);
        var rootContext = ownerContext.InjectFieldContext("Snapshot", snapshotContext, ReflectionFieldAttributes.Private);
        rootContext.Offset = 0x28;
        var leafContext = snapshotContext.InjectFieldContext("LastGrantedRunId", app.SystemTypes.SystemInt32Type, ReflectionFieldAttributes.Public);
        leafContext.Offset = 0x10;

        var returnContext = returnsVoid
            ? app.SystemTypes.SystemVoidType
            : returnByReference
                ? app.SystemTypes.SystemInt32Type.MakeByReferenceType()
                : app.SystemTypes.SystemInt32Type;
        var methodContext = ownerContext.InjectMethodContext(methodName, returnContext, ReflectionMethodAttributes.Public, []);
        var thisLocal = new LocalVariable("this", new Register(null, "x0"), ownerContext) { IsThis = true };
        methodContext.Locals = [thisLocal];
        methodContext.ParameterLocals = [thisLocal];
        methodContext.AnalysisWarnings = [];

        var module = new ModuleDefinition("NestedFieldTests.dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        var snapshotType = new TypeDefinition("Cpp2IL.Core.Tests", "SnapshotForIl", AsmTypeAttributes.Public | AsmTypeAttributes.Sealed | AsmTypeAttributes.SequentialLayout);
        var ownerType = new TypeDefinition("Cpp2IL.Core.Tests", "BalanceTopUpModelForIl", AsmTypeAttributes.Public | AsmTypeAttributes.Class);
        module.TopLevelTypes.Add(snapshotType);
        module.TopLevelTypes.Add(ownerType);
        snapshotContext.PutExtraData("AsmResolverType", snapshotType);
        ownerContext.PutExtraData("AsmResolverType", ownerType);

        var rootDefinition = new FieldDefinition("Snapshot", AsmFieldAttributes.Private, snapshotType.ToTypeSignature(true));
        var leafDefinition = new FieldDefinition("LastGrantedRunId", AsmFieldAttributes.Public, module.CorLibTypeFactory.Int32);
        ownerType.Fields.Add(rootDefinition);
        snapshotType.Fields.Add(leafDefinition);
        rootContext.PutExtraData("AsmResolverField", rootDefinition);
        leafContext.PutExtraData("AsmResolverField", leafDefinition);

        TypeSignature returnSignature = returnsVoid
            ? module.CorLibTypeFactory.Void
            : returnByReference
                ? module.CorLibTypeFactory.Int32.MakeByReferenceType()
                : module.CorLibTypeFactory.Int32;
        var method = new MethodDefinition(methodName, AsmMethodAttributes.Public, MethodSignature.CreateInstance(returnSignature));
        ownerType.Methods.Add(method);

        return new Fixture(methodContext, method, new FieldReference(
            new FieldAnalysisContext[] { rootContext, leafContext }, thisLocal, 0x38));
    }

    private static ISILControlFlowGraph Graph(params Instruction[] instructions) => new([.. instructions]);

    private static List<CilOpCode> OpCodes(MethodDefinition method) =>
        [.. method.CilMethodBody!.Instructions.Select(i => i.OpCode)];

    private sealed record Fixture(MethodAnalysisContext Context, MethodDefinition Method, FieldReference Reference);
}
