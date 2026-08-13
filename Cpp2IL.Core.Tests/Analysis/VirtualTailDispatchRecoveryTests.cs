using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

public class VirtualTailDispatchRecoveryTests
{
    private ApplicationAnalysisContext _app = null!;
    private TypeAnalysisContext _objectType = null!;
    private MethodAnalysisContext _toString = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        _app = TestGameLoader.LoadSimple2019Game();
        _objectType = _app.SystemTypes.SystemObjectType;
        _toString = _objectType.GetMethod("ToString")!;
        Assert.That(_toString.Definition, Is.Not.Null);
        Assert.That(_objectType.Definition!.VtableCount, Is.GreaterThan(0));
    }

    [Test]
    public void ExactArm64ClassVtableTailBranchBecomesCallAndReturn()
    {
        var fixture = CreateFixture(_app.SystemTypes.SystemStringType);

        var changed = MetadataResolver.ResolveVirtualCalls(fixture.Method);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.True);
            Assert.That(fixture.Dispatch.OpCode, Is.EqualTo(OpCode.Call));
            Assert.That(fixture.Dispatch.IsVirtualDispatch, Is.True);
            Assert.That(fixture.Dispatch.Operands[0], Is.SameAs(_toString));
            Assert.That(fixture.Dispatch.Operands[2], Is.SameAs(fixture.Receiver));
            Assert.That(fixture.Block.Instructions[^1].OpCode, Is.EqualTo(OpCode.Return));
            Assert.That(fixture.Block.Instructions[^1].Operands[0], Is.SameAs(fixture.Dispatch.Operands[1]));
            Assert.That(fixture.Block.BlockType, Is.EqualTo(BlockType.Return));
        }
    }

    [Test]
    public void TailBranchWithWrongVtableAlignmentIsRejected()
    {
        var fixture = CreateFixture(_app.SystemTypes.SystemStringType, offsetAdjustment: 8);

        var changed = MetadataResolver.ResolveVirtualCalls(fixture.Method);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.False);
            Assert.That(fixture.Dispatch.OpCode, Is.EqualTo(OpCode.IndirectJump));
            Assert.That(fixture.Block.Instructions[^1], Is.SameAs(fixture.Dispatch));
        }
    }

    [Test]
    public void TailBranchWithIncompatibleManagedReturnTypeIsRejected()
    {
        var fixture = CreateFixture(_app.SystemTypes.SystemInt32Type);

        var changed = MetadataResolver.ResolveVirtualCalls(fixture.Method);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.False);
            Assert.That(fixture.Dispatch.OpCode, Is.EqualTo(OpCode.IndirectJump));
            Assert.That(fixture.Block.Instructions[^1], Is.SameAs(fixture.Dispatch));
        }
    }

    [Test]
    public void TailBranchWithoutCompleteRawArm64RegisterPayloadIsRejected()
    {
        var fixture = CreateFixture(_app.SystemTypes.SystemStringType, truncateRawArguments: true);

        var changed = MetadataResolver.ResolveVirtualCalls(fixture.Method);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.False);
            Assert.That(fixture.Dispatch.OpCode, Is.EqualTo(OpCode.IndirectJump));
            Assert.That(fixture.Block.Instructions[^1], Is.SameAs(fixture.Dispatch));
        }
    }

    private Fixture CreateFixture(
        TypeAnalysisContext callerReturnType,
        long offsetAdjustment = 0,
        bool truncateRawArguments = false)
    {
        var caller = new InjectedMethodAnalysisContext(
            _objectType,
            "Caller",
            callerReturnType,
            MethodAttributes.Public | MethodAttributes.Static,
            []);

        var pointerSize = _app.Binary.PointerSizeBytes;
        var slot = Enumerable.Range(0, _objectType.Definition!.VtableCount)
            .Single(i => ReferenceEquals(_app.ResolveContextForMethod(_objectType.Definition.VTable[i]), _toString));
        var slotOffset = (pointerSize == 8 ? 0x138L : 0xC0L) + 2L * pointerSize * slot + offsetAdjustment;
        var unmanagedArguments = _app.InstructionSet.CallingConventionResolver!.ResolveForUnmanaged(_app, 0).ToList();
        var receiverRegister = (Register)unmanagedArguments[0];
        var methodInfoRegister = (Register)unmanagedArguments[1];
        var receiver = new LocalVariable("receiver", receiverRegister, _objectType);
        var klass = new LocalVariable(
            "klass",
            new Register(null, "X8"),
            new RuntimeClassTypeAnalysisContext(_objectType, _objectType.DeclaringAssembly));
        var target = new LocalVariable("target", new Register(null, "X9"));
        var methodInfo = new LocalVariable("methodInfo", methodInfoRegister);
        var staleReturn = new LocalVariable("staleReturn", _app.InstructionSet.CallingConventionResolver.ReturnRegister(_toString));

        var loadTarget = new Instruction(0, OpCode.Move, target, new MemoryOperand(klass, null, slotOffset));
        var loadMethodInfo = new Instruction(1, OpCode.Move, methodInfo, new MemoryOperand(klass, null, slotOffset + pointerSize));
        var rawArguments = unmanagedArguments;
        rawArguments[0] = receiver;
        rawArguments[1] = methodInfo;
        if (truncateRawArguments)
            rawArguments.RemoveAt(rawArguments.Count - 1);

        var operands = new List<IOperand> { target, staleReturn };
        operands.AddRange(rawArguments);
        var dispatch = new Instruction(2, OpCode.IndirectJump, operands);

        caller.ControlFlowGraph = new ISILControlFlowGraph([loadTarget, loadMethodInfo, dispatch]);
        caller.Locals = [receiver, klass, target, methodInfo, staleReturn];
        caller.ParameterLocals = [receiver, klass];
        caller.AnalysisWarnings = [];

        var block = caller.ControlFlowGraph.Blocks.Single(b => b.Instructions.Contains(dispatch));
        return new Fixture(caller, block, receiver, dispatch);
    }

    private sealed record Fixture(
        MethodAnalysisContext Method,
        Block Block,
        LocalVariable Receiver,
        Instruction Dispatch);
}
