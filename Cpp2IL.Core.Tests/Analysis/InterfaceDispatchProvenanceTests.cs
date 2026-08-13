using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

public class InterfaceDispatchProvenanceTests
{
    private ApplicationAnalysisContext _app = null!;
    private TypeAnalysisContext _interface = null!;
    private MethodAnalysisContext _slotMethod = null!;

    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        _app = TestGameLoader.LoadSimple2019Game();
        _interface = _app.GetAssemblyByName("mscorlib")!.GetTypeByFullName("System.IDisposable")!;
        _slotMethod = _interface.GetMethod("Dispose")!;
        Assert.That(_slotMethod.Definition, Is.Not.Null);
    }

    [Test]
    public void ExactPhiAndSxtwVtablePathRecoverTypedInterfaceCall()
    {
        var fixture = CreateFixture(_interface, new(IntegerExtendKind.SignExtend32, 4));

        InterfaceDispatchRecovery.Run(fixture.Method);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Dispatch.OpCode, Is.EqualTo(OpCode.CallVoid));
            Assert.That(fixture.Dispatch.Operands[0], Is.SameAs(_slotMethod));
            Assert.That(fixture.Dispatch.Operands[1], Is.SameAs(fixture.Receiver));
            Assert.That(fixture.SlowHelper.OpCode, Is.EqualTo(OpCode.Nop));
        }
    }

    [Test]
    public void PlainAddWithSameGraphShapeIsRejected()
    {
        var fixture = CreateFixture(_interface, null);

        InterfaceDispatchRecovery.Run(fixture.Method);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Dispatch.OpCode, Is.EqualTo(OpCode.IndirectCall));
            Assert.That(fixture.SlowHelper.OpCode, Is.EqualTo(OpCode.Call));
        }
    }

    [Test]
    public void RuntimeGlobalWithoutTypedInterfaceReceiverIsRejected()
    {
        var fixture = CreateFixture(
            _app.SystemTypes.SystemObjectType,
            new(IntegerExtendKind.SignExtend32, 4));

        InterfaceDispatchRecovery.Run(fixture.Method);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Dispatch.OpCode, Is.EqualTo(OpCode.IndirectCall));
            Assert.That(fixture.SlowHelper.OpCode, Is.EqualTo(OpCode.Call));
        }
    }

    private Fixture CreateFixture(TypeAnalysisContext receiverType, IntegerSourceModifier? modifier)
    {
        var caller = new InjectedMethodAnalysisContext(
            _app.SystemTypes.SystemObjectType,
            "Caller",
            _app.SystemTypes.SystemVoidType,
            MethodAttributes.Public | MethodAttributes.Static,
            []);

        var slot = _slotMethod.Definition!.slot;
        var receiverRoot = new LocalVariable("receiverRoot", new Register(null, "X19"), receiverType);
        var receiver = new LocalVariable("receiver", new Register(null, "X0"), receiverType);
        var klass = new LocalVariable("klass", new Register(null, "X8"));
        var offsets = new LocalVariable("offsets", new Register(null, "X10"));
        var adjustedOffset = new LocalVariable("adjustedOffset", new Register(null, "X9"));
        var entryBase = new LocalVariable("entryBase", new Register(null, "X8"));
        var fastInvokeData = new LocalVariable("fastInvokeData", new Register(null, "X0"));
        var slowInvokeData = new LocalVariable("slowInvokeData", new Register(null, "X0"));
        var invokeData = new LocalVariable("invokeData", new Register(null, "X0"));
        var target = new LocalVariable("target", new Register(null, "X8"));
        var result = new LocalVariable("result", new Register(null, "X0"));
        var methodInfo = new LocalVariable("methodInfo", new Register(null, "X1"));
        var runtimeInterfaceGlobal = new LocalVariable("runtimeInterfaceGlobal", new Register(null, "X10"));

        var copyReceiver = new Instruction(0, OpCode.Move, receiver, receiverRoot);
        var loadKlass = new Instruction(1, OpCode.Move, klass, new MemoryOperand(receiverRoot));
        var loadOffsets = new Instruction(2, OpCode.Move, offsets, new MemoryOperand(klass, null, 0xB0));
        var adjustSlot = new Instruction(3, OpCode.Add, adjustedOffset, new MemoryOperand(offsets), new Immediate(slot));
        var addEntry = new Instruction(4, OpCode.Add, entryBase, klass, adjustedOffset)
        {
            IntegerSource2Modifier = modifier,
        };
        var addVtable = new Instruction(5, OpCode.Add, fastInvokeData, entryBase, new Immediate(0x138));
        var loadRuntimeGlobal = new Instruction(6, OpCode.Move, runtimeInterfaceGlobal, new MemoryOperand(addend: 0x1234));

        var helperOperands = new List<IOperand>
        {
            new Immediate(0x1AFA348), slowInvokeData, receiver,
            new MemoryOperand(runtimeInterfaceGlobal), new Immediate(slot),
        };
        helperOperands.AddRange(_app.InstructionSet.CallingConventionResolver!.ResolveForUnmanaged(_app, 0).Skip(3));
        var slowHelper = new Instruction(7, OpCode.Call, helperOperands);

        var phi = new Instruction(8, OpCode.Phi, invokeData, slowInvokeData, fastInvokeData);
        var loadTarget = new Instruction(9, OpCode.Move, target, new MemoryOperand(invokeData));
        var loadMethodInfo = new Instruction(10, OpCode.Move, methodInfo, new MemoryOperand(invokeData, null, 8));

        var rawArguments = _app.InstructionSet.CallingConventionResolver.ResolveForUnmanaged(_app, 0).ToList();
        rawArguments[0] = receiver;
        rawArguments[1] = methodInfo;
        var dispatchOperands = new List<IOperand> { target, result };
        dispatchOperands.AddRange(rawArguments);
        var dispatch = new Instruction(11, OpCode.IndirectCall, dispatchOperands);

        caller.ControlFlowGraph = new ISILControlFlowGraph(
        [
            copyReceiver, loadKlass, loadOffsets, adjustSlot, addEntry, addVtable,
            loadRuntimeGlobal, slowHelper, phi, loadTarget, loadMethodInfo, dispatch,
            new Instruction(12, OpCode.Return),
        ]);
        caller.Locals =
        [
            receiverRoot, receiver, klass, offsets, adjustedOffset, entryBase, fastInvokeData,
            slowInvokeData, invokeData, target, result, methodInfo, runtimeInterfaceGlobal,
        ];
        caller.ParameterLocals = [receiverRoot];
        caller.AnalysisWarnings = [];

        return new Fixture(caller, receiver, slowHelper, dispatch);
    }

    private sealed record Fixture(
        MethodAnalysisContext Method,
        LocalVariable Receiver,
        Instruction SlowHelper,
        Instruction Dispatch);
}
