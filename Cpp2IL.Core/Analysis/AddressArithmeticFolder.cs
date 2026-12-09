using System;
using System.Collections.Generic;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Folds address arithmetic back into memory accesses. ARM64 materialises a field address in a
/// scratch register whenever the offset does not fit the addressing mode (or the address is
/// needed twice): <c>add x8, x19, #0x40; str x0, [x8]</c>. Left alone, the access is
/// <c>[t + 0]</c> where <c>t</c> is a scratch local, so <see cref="MetadataResolver.ResolveFieldOffsets"/>
/// - which matches a displacement against the base object's layout - resolves nothing, and the
/// unrecognised store later degrades to a plain local store, silently dropping the field write.
/// x86 never reaches that path because its lifter folds the offset into the operand directly.
///
/// This pass is exact rather than heuristic: where a memory operand's base local is defined
/// (in SSA form, where every local has one version-stable definition) as <c>base +/- k</c> for a
/// constant <c>k</c> - chasing chains of such adds/subs and plain local-to-local copies - the
/// access <c>[t + a]</c> is rewritten to <c>[base + (k + a)]</c>. Anything that is not provably
/// of that shape (a load, a call result, a phi, a scaled register add, an ambiguous definition)
/// is left untouched. It runs in SSA before the type/field fixpoint so the folded displacement
/// is available to field resolution. The defining arithmetic itself is left in place; the
/// dead-code passes that run later remove the uses this makes dead.
/// </summary>
public static class AddressArithmeticFolder
{
    public static bool Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!);

    public static bool Run(ISILControlFlowGraph cfg)
    {
        var definitions = SingleDefinitions(cfg);
        var changed = false;

        foreach (var instruction in cfg.Instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                switch (instruction.Operands[i])
                {
                    case MemoryOperand memory when TryFold(memory, definitions, out var folded):
                        instruction.SetOperand(i, folded);
                        changed = true;
                        break;

                    case AddressOf { Target: MemoryOperand addressed } addressOf
                        when TryFold(addressed, definitions, out var foldedAddress):
                        addressOf.Target = foldedAddress;
                        instruction.SetOperand(i, addressOf);
                        changed = true;
                        break;
                }
            }
        }

        return changed;
    }

    private static bool TryFold(
        MemoryOperand memory,
        Dictionary<LocalVariable, Instruction?> definitions,
        out MemoryOperand folded)
    {
        folded = memory;

        if (memory.Base is not LocalVariable t)
            return false;

        if (ResolveBaseOffset(t, definitions, new HashSet<LocalVariable>(), out var baseLocal, out var offset))
        {
            // Nothing to gain: the local already is its own resolved base at offset zero.
            if (ReferenceEquals(baseLocal, t) && offset == 0)
                return false;

            try
            {
                folded.Addend = checked(memory.Addend + offset);
            }
            catch (OverflowException)
            {
                return false;
            }

            folded.Base = baseLocal;
            return true;
        }

        return false;
    }

    // Resolves a local to (ultimate base, accumulated constant offset) by chasing its single
    // SSA definition: plain copies, and adds/subs of a local with an immediate constant.
    // A local with no definition (a parameter, or the result of a load/call/phi) is its own
    // ultimate base at offset zero. Returns false only where chasing is not exact: a cycle, an
    // ambiguous (multiply-defined) local, a scaled register add, or constant overflow.
    private static bool ResolveBaseOffset(
        LocalVariable local,
        Dictionary<LocalVariable, Instruction?> definitions,
        HashSet<LocalVariable> visited,
        out LocalVariable baseLocal,
        out long offset)
    {
        baseLocal = local;
        offset = 0;

        if (!visited.Add(local))
            return false; // cyclic definition - not a shape SSA produces, but never loop on it

        if (!definitions.TryGetValue(local, out var definition))
            return true; // no definition: this local is the ultimate base

        if (definition == null)
            return false; // multiply defined: ambiguous, refuse to guess

        switch (definition.OpCode)
        {
            case OpCode.Move when definition.Operands.Count >= 2
                                    && definition.Operands[1] is LocalVariable copySource:
                return ResolveBaseOffset(copySource, definitions, visited, out baseLocal, out offset);

            case OpCode.Add or OpCode.Subtract:
            {
                // A scaled/extension-modified register add is not plain constant arithmetic.
                if (definition.IntegerSource2Modifier != null || definition.Operands.Count != 3)
                    return false;

                var left = definition.Operands[1];
                var right = definition.Operands[2];

                LocalVariable candidate;
                long delta;
                if (definition.OpCode == OpCode.Add)
                {
                    if (left is LocalVariable leftLocal && right is Immediate leftImm)
                        (candidate, delta) = (leftLocal, leftImm.Value);
                    else if (right is LocalVariable rightLocal && left is Immediate rightImm)
                        (candidate, delta) = (rightLocal, rightImm.Value);
                    else
                        return false;
                }
                else
                {
                    // Only base - k is affine in the base; k - base is not.
                    if (left is not LocalVariable subLocal || right is not Immediate subImm
                        || subImm.Value == long.MinValue)
                        return false;

                    (candidate, delta) = (subLocal, -subImm.Value);
                }

                if (!ResolveBaseOffset(candidate, definitions, visited, out baseLocal, out var candidateOffset))
                    return false;

                try
                {
                    offset = checked(candidateOffset + delta);
                }
                catch (OverflowException)
                {
                    return false;
                }

                return true;
            }

            default:
                // A load, call result, phi, or anything else: the local is its own base, so an
                // access through a further add of it still folds (handled by the caller), but
                // the access through this local itself is already in its simplest form.
                return true;
        }
    }

    // The single defining instruction per local; a null value marks a local defined more than
    // once, which this exact pass must not chase. Mirrors ArrayRecovery.SingleDefinitions.
    private static Dictionary<LocalVariable, Instruction?> SingleDefinitions(ISILControlFlowGraph cfg)
    {
        var definitions = new Dictionary<LocalVariable, Instruction?>();

        foreach (var instruction in cfg.Instructions)
            if (instruction.Destination is LocalVariable destination)
                definitions[destination] = definitions.ContainsKey(destination) ? null : instruction;

        return definitions;
    }
}
