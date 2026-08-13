using System.Collections.Generic;
using System.Reflection;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

public class NestedFieldResolutionTests
{
    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2019Game();
    }

    [Test]
    public void ResolveFieldOffsets_RecoversNestedValueTypePathFromAbsoluteOffset()
    {
        var fixture = CreateFixture(new MemoryOperand(addend: 0x38));

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.True);

        var resolved = fixture.Instruction.Operands[1] as FieldReference;
        Assert.That(resolved, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(resolved!.FieldPath, Is.EqualTo(new[] { fixture.RootField, fixture.LeafField }));
            Assert.That(resolved.RootField, Is.SameAs(fixture.RootField));
            Assert.That(resolved.Field, Is.SameAs(fixture.LeafField));
            Assert.That(resolved.Offset, Is.EqualTo(0x38));
            Assert.That(resolved.Local, Is.SameAs(fixture.ThisLocal));
        });
    }

    [Test]
    public void ResolveFieldOffsets_RecoversAddressOfNestedValueTypeField()
    {
        var fixture = CreateFixture(new AddressOf(new MemoryOperand(addend: 0x38)));

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.True);

        Assert.That(fixture.Instruction.Operands[1], Is.TypeOf<AddressOf>());
        var resolved = ((AddressOf)fixture.Instruction.Operands[1]).Target as FieldReference;
        Assert.That(resolved, Is.Not.Null);
        Assert.That(resolved!.FieldPath, Is.EqualTo(new[] { fixture.RootField, fixture.LeafField }));
    }

    [Test]
    public void ResolveFieldOffsets_DoesNotClaimOffsetBeyondNextSibling()
    {
        var fixture = CreateFixture(new MemoryOperand(addend: 0x50));

        Assert.That(MetadataResolver.ResolveFieldOffsets(fixture.Method), Is.False);
        Assert.That(fixture.Instruction.Operands[1], Is.TypeOf<MemoryOperand>());
    }

    private static Fixture CreateFixture(IOperand source)
    {
        var app = Cpp2IlApi.CurrentAppContext!;
        var assembly = app.Assemblies[0];
        var systemValueType = app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.ValueType")!;
        var snapshot = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            "Snapshot",
            systemValueType,
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout);
        var owner = assembly.InjectType(
            "Cpp2IL.Core.Tests",
            "BalanceTopUpModel",
            app.SystemTypes.SystemObjectType,
            TypeAttributes.Public | TypeAttributes.Class);

        var root = owner.InjectFieldContext("<Snapshot>k__BackingField", snapshot, FieldAttributes.Private);
        root.Offset = 0x28;
        var next = owner.InjectFieldContext("NextField", app.SystemTypes.SystemInt32Type, FieldAttributes.Private);
        next.Offset = 0x40;
        var leaf = snapshot.InjectFieldContext("LastGrantedRunId", app.SystemTypes.SystemInt32Type, FieldAttributes.Public);
        leaf.Offset = 0x10;

        var method = owner.InjectMethodContext(
            "Read",
            app.SystemTypes.SystemInt32Type,
            MethodAttributes.Public,
            []);
        var thisLocal = new LocalVariable("this", new Register(null, "x0"), owner) { IsThis = true };
        var result = new LocalVariable("result", new Register(null, "x1"));

        if (source is MemoryOperand memory)
        {
            memory.Base = thisLocal;
            source = memory;
        }
        else if (source is AddressOf { Target: MemoryOperand addressedMemory } addressOf)
        {
            addressedMemory.Base = thisLocal;
            addressOf.Target = addressedMemory;
        }

        var instruction = new Instruction(0, OpCode.Move, result, source);
        method.ControlFlowGraph = new ISILControlFlowGraph(new List<Instruction>
        {
            instruction,
            new(1, OpCode.Return, result),
        });
        method.Locals = [thisLocal, result];
        method.ParameterLocals = [thisLocal];
        method.AnalysisWarnings = [];

        return new Fixture(method, instruction, thisLocal, root, leaf);
    }

    private sealed record Fixture(
        MethodAnalysisContext Method,
        Instruction Instruction,
        LocalVariable ThisLocal,
        FieldAnalysisContext RootField,
        FieldAnalysisContext LeafField);
}
