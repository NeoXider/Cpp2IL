using System.Collections.Generic;
using System.Reflection;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

public class ByRefFieldResolutionTests
{
    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2019Game();
    }

    [Test]
    public void ResolveFieldOffsets_RecoversFieldThroughValueTypeByRef()
    {
        var fixture = CreateFixture(valueTypeReferent: true, offset: 0x18);

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.True);

        var resolved = fixture.Instruction.Operands[1] as FieldReference;
        Assert.That(resolved, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(resolved!.Field, Is.SameAs(fixture.Field));
            Assert.That(resolved.Local, Is.SameAs(fixture.ByRefLocal));
            Assert.That(resolved.Offset, Is.EqualTo(0x18));
        });
    }

    [Test]
    public void ResolveFieldOffsets_RecoversAddressOfFieldThroughValueTypeByRef()
    {
        var fixture = CreateFixture(valueTypeReferent: true, offset: 0x18, addressOf: true);

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.True);

        Assert.That(fixture.Instruction.Operands[1], Is.TypeOf<AddressOf>());
        var resolved = ((AddressOf)fixture.Instruction.Operands[1]).Target as FieldReference;
        Assert.That(resolved, Is.Not.Null);
        Assert.That(resolved!.Field, Is.SameAs(fixture.Field));
    }

    [Test]
    public void ResolveFieldOffsets_DoesNotTreatReferenceTypeByRefAsObjectBase()
    {
        var fixture = CreateFixture(valueTypeReferent: false, offset: 0x18);

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.False);
        Assert.That(fixture.Instruction.Operands[1], Is.TypeOf<MemoryOperand>());
    }

    [Test]
    public void ResolveFieldOffsets_DoesNotGuessUnknownValueTypeByRefOffset()
    {
        var fixture = CreateFixture(valueTypeReferent: true, offset: 0x1C);

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.False);
        Assert.That(fixture.Instruction.Operands[1], Is.TypeOf<MemoryOperand>());
    }

    private static Fixture CreateFixture(bool valueTypeReferent, long offset, bool addressOf = false)
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var assembly = app.Assemblies[0];
        var referent = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            valueTypeReferent ? "ProgressResult" : "ProgressResultClass",
            valueTypeReferent
                ? app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.ValueType")!
                : app.SystemTypes.SystemObjectType,
            TypeAttributes.Public | (valueTypeReferent
                ? TypeAttributes.Sealed | TypeAttributes.SequentialLayout
                : TypeAttributes.Class));
        // Use a nested value-type path because injected fields intentionally have no native backing
        // data. The production path also handles direct fields whose offsets come from LibCpp2IL.
        var nested = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            valueTypeReferent ? "ProgressTotals" : "ProgressClassTotals",
            app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.ValueType")!,
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout);
        var rootField = referent.InjectFieldContext("Totals", nested, FieldAttributes.Public);
        rootField.Offset = 0x10;
        var field = nested.InjectFieldContext("PaidTotal", app.SystemTypes.SystemInt64Type, FieldAttributes.Public);
        field.Offset = 0x08;

        var owner = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            valueTypeReferent ? "ByRefValueTypeConsumer" : "ByRefReferenceTypeConsumer",
            app.SystemTypes.SystemObjectType,
            TypeAttributes.Public | TypeAttributes.Class);
        var method = owner.InjectMethodContext("Read", app.SystemTypes.SystemInt64Type, MethodAttributes.Public | MethodAttributes.Static, []);
        var byRef = new LocalVariable("result", new Register(null, "x1"), referent.MakeByReferenceType());
        var loaded = new LocalVariable("loaded", new Register(null, "x0"));
        IOperand source = new MemoryOperand(byRef, addend: offset);
        if (addressOf)
            source = new AddressOf(source);

        var instruction = new Instruction(0, OpCode.Move, loaded, source);
        method.ControlFlowGraph = new ISILControlFlowGraph(new List<Instruction>
        {
            instruction,
            new(1, OpCode.Return, loaded),
        });
        method.Locals = [byRef, loaded];
        method.ParameterLocals = [byRef];
        method.AnalysisWarnings = [];

        return new Fixture(method, instruction, byRef, field);
    }

    private sealed record Fixture(
        MethodAnalysisContext Method,
        Instruction Instruction,
        LocalVariable ByRefLocal,
        FieldAnalysisContext Field);
}
