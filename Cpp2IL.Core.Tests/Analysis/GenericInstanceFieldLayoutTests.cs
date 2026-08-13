using System.Collections.Generic;
using System.Reflection;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using LibCpp2IL.BinaryStructures;

namespace Cpp2IL.Core.Tests.Analysis;

public class GenericInstanceFieldLayoutTests
{
    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2019Game();
    }

    [Test]
    public void ResolveFieldOffsets_RecoversClosedGenericFieldWhenValueArgumentIsStoredInArray()
    {
        var fixture = CreateVectorFixture(Cpp2IlApi.CurrentAppContext!.SystemTypes.SystemInt32Type, 0x18);

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.True);

        var resolved = fixture.Instruction.Operands[1] as FieldReference;
        Assert.That(resolved, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(resolved!.Field, Is.TypeOf<ConcreteGenericFieldAnalysisContext>());
            Assert.That(((ConcreteGenericFieldAnalysisContext)resolved.Field).BaseFieldContext, Is.SameAs(fixture.SizeField));
            Assert.That(resolved.Field.FieldType, Is.SameAs(Cpp2IlApi.CurrentAppContext!.SystemTypes.SystemInt32Type));
        });
    }

    [Test]
    public void ResolveFieldOffsets_RecoversFieldAfterArrayOfUserValueType()
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var valueType = app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.ValueType")!;
        var coordinate = app.Assemblies[0].InjectType(
            "Cpp2IL.Core.Tests",
            "Coordinate",
            valueType,
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout);
        var fixture = CreateVectorFixture(coordinate, 0x18);

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.True);
        Assert.That(((FieldReference)fixture.Instruction.Operands[1]).Field.Name, Is.EqualTo("_size"));
    }

    [Test]
    public void ResolveFieldOffsets_DoesNotAssumeInlineUserValueTypeSize()
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var assembly = app.Assemblies[0];
        var valueType = app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.ValueType")!;
        var payload = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            "Payload",
            valueType,
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout);
        var definition = CreateGenericDefinition("Holder");
        var parameter = definition.GenericParameters[0];
        definition.InjectFieldContext("Value", parameter, FieldAttributes.Public);
        var fixture = CreateMethodFixture(new GenericInstanceTypeAnalysisContext(definition, [payload]), 0x10);

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.False);
        Assert.That(fixture.Instruction.Operands[1], Is.TypeOf<MemoryOperand>());
    }

    [Test]
    public void ResolveFieldOffsets_DoesNotGuessUnknownClosedGenericOffset()
    {
        var fixture = CreateVectorFixture(Cpp2IlApi.CurrentAppContext!.SystemTypes.SystemInt32Type, 0x1A);

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.False);
        Assert.That(fixture.Instruction.Operands[1], Is.TypeOf<MemoryOperand>());
    }

    private static VectorFixture CreateVectorFixture(TypeAnalysisContext argument, long offset)
    {
        var definition = CreateGenericDefinition("Vector");
        var parameter = definition.GenericParameters[0];
        definition.InjectFieldContext("_items", parameter.MakeSzArrayType(), FieldAttributes.Private);
        var size = definition.InjectFieldContext("_size", Cpp2IlApi.CurrentAppContext!.SystemTypes.SystemInt32Type, FieldAttributes.Private);
        var methodFixture = CreateMethodFixture(new GenericInstanceTypeAnalysisContext(definition, [argument]), offset);
        return new VectorFixture(methodFixture.Method, methodFixture.Instruction, size);
    }

    private static InjectedTypeAnalysisContext CreateGenericDefinition(string name)
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var definition = app.Assemblies[0].InjectType(
            "Cpp2IL.Core.Tests",
            name,
            app.SystemTypes.SystemObjectType,
            TypeAttributes.Public | TypeAttributes.Class);
        definition.GenericParameters.Add(new GenericParameterTypeAnalysisContext(
            "T",
            0,
            Il2CppTypeEnum.IL2CPP_TYPE_VAR,
            GenericParameterAttributes.None,
            definition));
        return definition;
    }

    private static MethodFixture CreateMethodFixture(GenericInstanceTypeAnalysisContext instance, long offset)
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var owner = app.Assemblies[0].InjectType(
            "Cpp2IL.Core.Tests",
            "Consumer",
            app.SystemTypes.SystemObjectType,
            TypeAttributes.Public | TypeAttributes.Class);
        var method = owner.InjectMethodContext("Read", app.SystemTypes.SystemInt32Type, MethodAttributes.Public | MethodAttributes.Static, []);
        var source = new LocalVariable("source", new Register(null, "x0"), instance);
        var result = new LocalVariable("result", new Register(null, "x1"));
        var instruction = new Instruction(0, OpCode.Move, result, new MemoryOperand(source, addend: offset));
        method.ControlFlowGraph = new ISILControlFlowGraph(new List<Instruction>
        {
            instruction,
            new(1, OpCode.Return, result),
        });
        method.Locals = [source, result];
        method.ParameterLocals = [source];
        method.AnalysisWarnings = [];
        return new MethodFixture(method, instruction);
    }

    private sealed record MethodFixture(MethodAnalysisContext Method, Instruction Instruction);
    private sealed record VectorFixture(MethodAnalysisContext Method, Instruction Instruction, FieldAnalysisContext SizeField);
}
