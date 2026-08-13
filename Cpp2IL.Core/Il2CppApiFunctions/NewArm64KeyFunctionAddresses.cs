using System;
using System.Collections.Generic;
using System.Linq;
using Disarm;
using Disarm.InternalDisassembly;
using Cpp2IL.Core.Logging;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Il2CppApiFunctions;

public class NewArm64KeyFunctionAddresses : BaseKeyFunctionAddresses
{
    private const int MaxWriteBarrierInstructions = 24;
    private const int MaxWriteBarrierThunkDepth = 4;
    private const int MaxKeyFunctionThunkDepth = 4;

    private List<Arm64Instruction>? _cachedDisassembledBytes;

    private List<Arm64Instruction> DisassembleTextSection()
    {
        if (_cachedDisassembledBytes == null)
        {
            var binary = _appContext.Binary;
            var toDisasm = binary.GetEntirePrimaryExecutableSection();
            _cachedDisassembledBytes = Disassembler.Disassemble(toDisasm, binary.GetVirtualAddressOfPrimaryExecutableSection(), new(true, true, false)).ToList();
        }

        return _cachedDisassembledBytes;
    }

    private HashSet<ulong> CallTargets => field ??=
    [
        .. DisassembleTextSection()
            .Where(i => i.Mnemonic == Arm64Mnemonic.BL)
            .Select(i => i.BranchTarget)
    ];

    private bool IsFunctionStart(IReadOnlyList<Arm64Instruction> disassembly, int index) =>
        IsFunctionStart(disassembly, index, CallTargets);

    internal static bool IsFunctionStart(IReadOnlyList<Arm64Instruction> disassembly, int index, ISet<ulong> callTargets)
    {
        if (callTargets.Contains(disassembly[index].Address))
            return true;

        if (index == 0)
            return true;

        // it's a function start if the previous instruction can't fall through into it
        var previous = disassembly[index - 1];
        return previous.Mnemonic is Arm64Mnemonic.RET or Arm64Mnemonic.RETAA or Arm64Mnemonic.RETAB or Arm64Mnemonic.BR or Arm64Mnemonic.BRK or Arm64Mnemonic.INVALID
               || (previous.Mnemonic == Arm64Mnemonic.B && previous.MnemonicConditionCode is Arm64ConditionCode.NONE or Arm64ConditionCode.AL);
    }

    protected override IEnumerable<ulong> FindAllThunkFunctions(ulong addr, uint maxBytesBack = 0, params ulong[] addressesToIgnore)
    {
        //Disassemble .text
        var disassembly = DisassembleTextSection();

        for (var index = 0; index < disassembly.Count; index++)
        {
            var instruction = disassembly[index];

            // a thunk ends by tail-calling the real function
            if (instruction.Mnemonic != Arm64Mnemonic.B || instruction.MnemonicConditionCode is not (Arm64ConditionCode.NONE or Arm64ConditionCode.AL) || instruction.BranchTarget != addr)
                continue;

            if (addressesToIgnore.Contains(instruction.Address))
                continue;

            // walk back over any setup instructions to the start of the function containing the branch,
            // bailing if it's too far away to be a thunk
            var maxInstructionsBack = (int)(maxBytesBack / 4);
            for (var back = 0; back <= maxInstructionsBack && index - back >= 0; back++)
            {
                if (!IsFunctionStart(disassembly, index - back))
                    continue;

                var start = disassembly[index - back].Address;
                if (!addressesToIgnore.Contains(start))
                    yield return start;

                break;
            }
        }
    }

    protected override ulong FindFirstCallTargetInMethod(ulong methodVa)
    {
        var instructions = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, methodVa, false);
        var call = instructions.FirstOrDefault(i => i.Mnemonic == Arm64Mnemonic.BL);
        return call.Mnemonic == Arm64Mnemonic.BL ? call.BranchTarget : 0;
    }

    protected override ulong GetObjectIsInstFromSystemType()
    {
        Logger.Verbose("\tTrying to use System.RuntimeTypeHandle::IsInstanceOfType to find il2cpp::vm::Object::IsInst...");
        var typeIsInstanceOfType = ReflectionCache.GetType("RuntimeTypeHandle", "System")?.Methods?
            .FirstOrDefault(m => m.Name == "IsInstanceOfType" && m.Parameters?.Length == 2);
        if (typeIsInstanceOfType == null)
        {
            Logger.VerboseNewline("Type or method not found, aborting.");
            return 0;
        }

        Logger.Verbose($"IsInstanceOfType found at 0x{typeIsInstanceOfType.MethodPointer:X}...");

        // RuntimeTypeHandle.IsInstanceOfType converts the RuntimeType to an Il2CppClass, calls
        // Object::IsInst and converts the returned object pointer to bool. Requiring the pointer-to-bool
        // tail prevents the Unity 6 System.Type virtual-dispatch body from misidentifying class-init.
        // The managed declaration itself can be a pure one-instruction B thunk, so follow only that
        // exact shape before inspecting the implementation body.
        var target = FindPointerToBooleanCallTargetThroughPureBranchThunks(
            typeIsInstanceOfType.MethodPointer,
            address => NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, address, false),
            MaxKeyFunctionThunkDepth);
        if (target == 0)
        {
            Logger.VerboseNewline("Method does not match expected signature. Aborting.");
            return 0;
        }

        Logger.VerboseNewline($"Success. IsInst found at 0x{target:X}");
        return target;
    }

    internal static ulong FindPointerToBooleanCallTargetThroughPureBranchThunks(
        ulong methodAddress,
        Func<ulong, IReadOnlyList<Arm64Instruction>> bodyProvider,
        int maxDepth)
    {
        var visited = new HashSet<ulong>();

        for (var depth = 0; depth <= maxDepth && visited.Add(methodAddress); depth++)
        {
            var instructions = bodyProvider(methodAddress);
            if (FindPointerToBooleanCallTarget(instructions) is not 0 and var target)
                return target;

            if (instructions.Count != 1
                || instructions[0].Mnemonic != Arm64Mnemonic.B
                || instructions[0].MnemonicConditionCode is not (Arm64ConditionCode.NONE or Arm64ConditionCode.AL))
                return 0;

            methodAddress = instructions[0].BranchTarget;
        }

        return 0;
    }

    internal static ulong FindPointerToBooleanCallTarget(IReadOnlyList<Arm64Instruction> instructions)
    {
        var matches = new List<ulong>();

        for (var index = 0; index + 2 < instructions.Count; index++)
        {
            var call = instructions[index];
            var compare = instructions[index + 1];
            var set = instructions[index + 2];

            if (call.Mnemonic != Arm64Mnemonic.BL
                || compare.Mnemonic != Arm64Mnemonic.CMP
                || compare.Op0Reg is not (Arm64Register.X0 or Arm64Register.W0)
                || compare.Op1Kind != Arm64OperandKind.Immediate
                || compare.Op1Imm != 0
                || set.Mnemonic != Arm64Mnemonic.CSET
                || set.Op0Reg != Arm64Register.W0
                || set.FinalOpConditionCode != Arm64ConditionCode.NE)
                continue;

            matches.Add(call.BranchTarget);
        }

        return matches.Count == 1 ? matches[0] : 0;
    }

    protected override void FindInstructionSetSpecificAliases()
    {
        var disassembly = DisassembleTextSection();

        RegisterPureBranchAliases(disassembly, il2cpp_vm_object_box, nameof(il2cpp_vm_object_box));
        RegisterPureBranchAliases(disassembly, il2cpp_vm_object_unbox, nameof(il2cpp_vm_object_unbox));
        RegisterPureBranchAliases(disassembly, il2cpp_vm_object_is_inst, nameof(il2cpp_vm_object_is_inst));
    }

    private void RegisterPureBranchAliases(IReadOnlyList<Arm64Instruction> disassembly, ulong canonicalAddress, string semanticName)
    {
        if (canonicalAddress == 0)
            return;

        foreach (var alias in CollectPureBranchThunkAliases(disassembly, canonicalAddress, CallTargets, MaxKeyFunctionThunkDepth))
            RegisterValidatedAlias(semanticName, alias);
    }

    internal static IReadOnlyCollection<ulong> CollectPureBranchThunkAliases(
        IReadOnlyList<Arm64Instruction> disassembly,
        ulong canonicalAddress,
        ISet<ulong> callTargets,
        int maxDepth)
    {
        var aliases = new HashSet<ulong>();
        var frontier = new List<ulong> { canonicalAddress };

        for (var depth = 0; depth < maxDepth && frontier.Count > 0; depth++)
        {
            var next = new List<ulong>();

            foreach (var target in frontier)
            {
                for (var index = 0; index < disassembly.Count; index++)
                {
                    var instruction = disassembly[index];
                    if (instruction.Mnemonic != Arm64Mnemonic.B
                        || instruction.MnemonicConditionCode is not (Arm64ConditionCode.NONE or Arm64ConditionCode.AL)
                        || instruction.BranchTarget != target
                        || !IsFunctionStart(disassembly, index, callTargets)
                        || !aliases.Add(instruction.Address))
                        continue;

                    next.Add(instruction.Address);
                }
            }

            frontier = next;
        }

        return aliases;
    }

    protected override ulong GetWriteBarrier()
    {
        Logger.Verbose("\tLooking for Il2CppCodeGenWriteBarrier via the ARM64 card-table implementation...");

        var disassembly = DisassembleTextSection();
        var implementations = FindWriteBarrierImplementations(disassembly).ToList();
        var aliases = new HashSet<ulong>(implementations);
        var frontier = implementations;

        // Managed code normally calls a tiny codegen thunk, not the card-table implementation itself.
        // Walk only pure B-only thunk chains outwards. Store-and-tail-call wrappers are deliberately
        // excluded: rewriting one of those as a write barrier would also erase its managed field store.
        for (var depth = 0; depth < MaxWriteBarrierThunkDepth && frontier.Count > 0; depth++)
        {
            var next = new List<ulong>();
            foreach (var target in frontier)
            {
                foreach (var thunk in FindPureBranchThunks(disassembly, target))
                {
                    if (aliases.Add(thunk))
                        next.Add(thunk);
                }
            }

            frontier = next;
        }

        var best = aliases
            .Select(address => (Address: address, Callers: CountDirectCalls(disassembly, address)))
            .OrderByDescending(candidate => candidate.Callers)
            .ThenBy(candidate => candidate.Address)
            .FirstOrDefault();

        // Agreement from at least two managed call sites avoids accepting an unrelated GC helper.
        if (best.Address == 0 || best.Callers < 2)
        {
            Logger.VerboseNewline($"Not found ({implementations.Count} implementation candidate(s)). Write barriers disabled?");
            return 0;
        }

        Logger.VerboseNewline($"Found at 0x{best.Address:X} ({best.Callers} direct callers, {implementations.Count} implementation candidate(s), {aliases.Count - implementations.Count} pure thunk alias(es))");
        return best.Address;
    }

    protected override void AttemptInstructionAnalysisToFillGaps()
    {
        base.AttemptInstructionAnalysisToFillGaps();

        if (il2cpp_codegen_initialize_runtime_metadata == 0
            || il2cpp_codegen_initialize_runtime_metadata_inline != 0)
            return;

        // Recent ARM64 Unity builds use two siblings around the same implementation:
        // a call+barrier wrapper and a B-only inline thunk which returns the initialized handle.
        // The generic thunk finder looks for a branch to the wrapper and therefore misses the sibling.
        var wrapper = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(
            _appContext.Binary, il2cpp_codegen_initialize_runtime_metadata, false);
        var implementation = wrapper.FirstOrDefault(instruction => instruction.Mnemonic == Arm64Mnemonic.BL);
        if (implementation.Mnemonic != Arm64Mnemonic.BL)
            return;

        var disassembly = DisassembleTextSection();
        var best = FindPureBranchThunks(disassembly, implementation.BranchTarget)
            .Where(address => address != il2cpp_codegen_initialize_runtime_metadata)
            .Select(address => (Address: address, Callers: CountDirectCalls(disassembly, address)))
            .OrderByDescending(candidate => candidate.Callers)
            .ThenBy(candidate => candidate.Address)
            .FirstOrDefault();

        if (best.Address == 0 || best.Callers < 2)
            return;

        il2cpp_codegen_initialize_runtime_metadata_inline = best.Address;
        Logger.VerboseNewline($"\tRecovered ARM64 inline metadata initializer at 0x{best.Address:X} ({best.Callers} direct callers)");
    }

    private IEnumerable<ulong> FindPureBranchThunks(List<Arm64Instruction> disassembly, ulong target)
    {
        for (var index = 0; index < disassembly.Count; index++)
        {
            var instruction = disassembly[index];
            if (instruction.Mnemonic != Arm64Mnemonic.B
                || instruction.MnemonicConditionCode is not (Arm64ConditionCode.NONE or Arm64ConditionCode.AL)
                || instruction.BranchTarget != target
                || !IsFunctionStart(disassembly, index))
                continue;

            yield return instruction.Address;
        }
    }

    private IEnumerable<ulong> FindWriteBarrierImplementations(List<Arm64Instruction> disassembly)
    {
        for (var start = 0; start < disassembly.Count; start++)
        {
            if (!IsFunctionStart(disassembly, start))
                continue;

            var sawFlagBranch = false;
            var sawPageShift = false;
            var sawPageExtract = false;
            var sawAtomicCall = false;

            for (var offset = 0; offset < MaxWriteBarrierInstructions && start + offset < disassembly.Count; offset++)
            {
                var instruction = disassembly[start + offset];

                if (offset > 0 && IsFunctionStart(disassembly, start + offset))
                    break;

                sawFlagBranch |= instruction.Mnemonic is Arm64Mnemonic.CBZ or Arm64Mnemonic.CBNZ;
                sawPageShift |= instruction.Mnemonic == Arm64Mnemonic.LSR
                                && instruction.Op1Reg == Arm64Register.X0
                                && instruction.Op2Imm == 12;
                sawPageExtract |= instruction.Mnemonic == Arm64Mnemonic.UBFX
                                  && instruction.Op1Reg == Arm64Register.X0;
                sawAtomicCall |= instruction.Mnemonic == Arm64Mnemonic.BL;

                if (instruction.Mnemonic is not (Arm64Mnemonic.RET or Arm64Mnemonic.RETAA or Arm64Mnemonic.RETAB))
                    continue;

                if (sawFlagBranch && sawPageShift && sawPageExtract && sawAtomicCall)
                    yield return disassembly[start].Address;

                break;
            }
        }
    }

    private static int CountDirectCalls(IEnumerable<Arm64Instruction> disassembly, ulong target) =>
        disassembly.Count(instruction => instruction.Mnemonic == Arm64Mnemonic.BL && instruction.BranchTarget == target);

    protected override ulong FindFunctionThisIsAThunkOf(ulong thunkPtr, bool prioritiseCall = false)
    {
        var instructions = NewArm64Utils.GetArm64MethodBodyAtVirtualAddress(_appContext.Binary, thunkPtr, false);

        var target = prioritiseCall ? Arm64Mnemonic.BL : Arm64Mnemonic.B;
        var matchingCall = instructions.FirstOrDefault(i => i.Mnemonic == target);

        if (matchingCall.Mnemonic == Arm64Mnemonic.INVALID)
        {
            target = target == Arm64Mnemonic.BL ? Arm64Mnemonic.B : Arm64Mnemonic.BL;
            matchingCall = instructions.FirstOrDefault(i => i.Mnemonic == target);
        }

        return matchingCall.Mnemonic != Arm64Mnemonic.INVALID ? matchingCall.BranchTarget : 0;
    }

    protected override int GetCallerCount(ulong toWhere)
    {
        //Disassemble .text
        var disassembly = DisassembleTextSection();

        //Find all jumps to the target address
        return disassembly.Count(i => i.Mnemonic is Arm64Mnemonic.B or Arm64Mnemonic.BL && i.BranchTarget == toWhere);
    }
}
