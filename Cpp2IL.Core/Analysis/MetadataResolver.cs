using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Extensions;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.Il2CppApiFunctions;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using LibCpp2IL;

namespace Cpp2IL.Core.Analysis;

public static class MetadataResolver
{
    public static void ResolveAll(MethodAnalysisContext method)
    {
        ResolveStringLiteralAccessors(method);
        ResolveCalls(method);
        ResolveGetter(method);
        ResolveMetadataUsages(method);
    }

    private static void ResolveStringLiteralAccessors(MethodAnalysisContext method)
    {
        var libContext = method.AppContext.LibCpp2IlContext;

        var definitions = new Dictionary<LocalVariable, Instruction>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
            if (instruction.Destination is LocalVariable destination)
                definitions[destination] = instruction;

        foreach (var instruction in method.ControlFlowGraph.Instructions)
        {
            if (instruction.OpCode != OpCode.Call || instruction.Operands[1] is not LocalVariable result)
                continue;

            for (var i = 2; i < instruction.Operands.Count; i++)
            {
                if (LiteralSlotAddress(instruction.Operands[i], definitions) is not { } address
                    || libContext.GetLiteralByAddress(address) is not { } literal)
                    continue;

                instruction.OpCode = OpCode.Move;
                instruction.SetOperands(result, new StringLiteral(literal));
                break;
            }
        }
    }

    private static ulong? LiteralSlotAddress(IOperand operand, Dictionary<LocalVariable, Instruction> definitions) =>
        operand switch
        {
            Immediate immediate => immediate.UnsignedValue,
            LocalVariable local when definitions.TryGetValue(local, out var definition)
                && definition is { OpCode: OpCode.Move, Operands: [_, Immediate immediate] } => immediate.UnsignedValue,
            _ => null,
        };

    /// <summary>
    /// Resolves <c>Move local, [absoluteAddress]</c> loads of IL2CPP metadata-usage globals into a
    /// strongly-typed operand: a string literal, a <see cref="TypeAnalysisContext"/> (an Il2CppType*/
    /// Il2CppClass* usage) or, for a MethodInfo* usage, a <see cref="RuntimeMethodInfoAnalysisContext"/>
    /// naming the method it refers to (also used to type the local - see <see cref="LocalVariables"/>),
    /// or likewise a <see cref="RuntimeFieldInfoAnalysisContext"/> for a FieldInfo* usage.
    /// </summary>
    private static void ResolveMetadataUsages(MethodAnalysisContext method)
    {
        var libContext = method.AppContext.LibCpp2IlContext;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode != OpCode.Move)
                continue;

            if (instruction.Operands[0] is not LocalVariable)
                continue;

            var address = instruction.Operands[1] switch
            {
                MemoryOperand { Base: null, Index: null, Scale: 0 } memory => (ulong)memory.Addend,
                Immediate immediate => immediate.UnsignedValue,
                _ => 0ul,
            };

            if (address == 0)
                continue;

            // String literal.
            var stringLiteral = libContext.GetLiteralByAddress(address);
            if (stringLiteral != null)
            {
                instruction.SetOperand(1, new StringLiteral(stringLiteral));
                continue;
            }

            // Type metadata usage (Il2CppType* / Il2CppClass*).
            if (method.DeclaringType is { } declaringType)
            {
                var typeGlobal = libContext.GetTypeGlobalByAddress(address);
                if (typeGlobal != null)
                {
                    instruction.SetOperand(1, declaringType.AppContext.ResolveIl2CppType(typeGlobal));
                    continue;
                }
            }

            // Method metadata usage (MethodInfo*). On metadata v27+ GetMethodGlobalByAddress can return
            // any global, so confirm it is actually a method before resolving - the resolver's switch
            // throws on other usage kinds.
            var methodUsage = libContext.GetMethodGlobalByAddress(address);
            if (methodUsage?.Type is MetadataUsageType.MethodDef or MetadataUsageType.MethodRef
                && method.AppContext.ResolveContextForMethod(methodUsage) is { DeclaringType: { } methodDeclaringType } methodContext)
            {
                instruction.SetOperand(1, new RuntimeMethodInfoAnalysisContext(methodContext, methodDeclaringType.DeclaringAssembly));
                continue;
            }

            // Field metadata usage (FieldInfo*), e.g. the RuntimeFieldHandle passed to InitializeArray.
            if (libContext.GetRawFieldGlobalByAddress(address) is { Type: MetadataUsageType.FieldInfo } fieldUsage
                && method.AppContext.ResolveContextForField(fieldUsage.AsField()) is { DeclaringType.DeclaringAssembly: { } fieldAssembly } fieldContext)
                instruction.SetOperand(1, new RuntimeFieldInfoAnalysisContext(fieldContext, fieldAssembly));
        }
    }

    /// <summary>
    /// Replaces every <c>[base + addend]</c> memory operand whose base is a typed local with a
    /// <see cref="FieldReference"/> to the field at that offset. Returns whether any operand was
    /// resolved this pass, so the type/field fixpoint can detect convergence: as more bases become
    /// typed (a field load types its result, which is the base of the next load), more offsets
    /// resolve, so this is re-run until it stops finding new fields.
    /// </summary>
    public static bool ResolveFieldOffsets(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                var operand = instruction.Operands[i];
                var addressOf = operand as AddressOf;
                var memoryOperand = addressOf?.Target ?? operand;

                if (memoryOperand is not MemoryOperand memory)
                    continue;

                // Has to be [base (local) + addend (field offset)]
                if (memory.Index != null || memory.Scale != 0)
                    continue;

                if (memory.Base is not LocalVariable local || local?.Type == null)
                    continue;

                // check if static field access
                var staticOwner = (local.Type as StaticFieldStorageTypeAnalysisContext)?.OwnerType;
                var owner = staticOwner ?? local.Type;

                // A managed byref to a value type points directly at the unboxed value. LibCpp2IL
                // already removes the Il2CppObject header from value-type field offsets, so
                // [refStruct + fieldOffset] has exactly the same offset domain as the referent's
                // fields. A byref to a reference type is deliberately excluded: it points at the
                // object-reference slot and must first be dereferenced before object fields can be
                // addressed.
                if (owner is ByRefTypeAnalysisContext { ElementType: { IsValueType: true } referent })
                    owner = referent;
                else if (owner is ByRefTypeAnalysisContext)
                    continue;

                var genericOwner = owner as GenericInstanceTypeAnalysisContext;

                FieldAnalysisContext? field;
                if (genericOwner != null && staticOwner == null)
                {
                    // Metadata has all-0 offsets for generic definitions, so instantiate every
                    // field type and recompute the closed layout. The calculator rejects any
                    // inline value type whose exact size/alignment is unknown.
                    field = GenericInstanceFieldLayout.FindFieldAtOffset(genericOwner, memory.Addend);
                }
                else if (staticOwner == null && owner.GenericParameters.Count > 0)
                {
                    // An open generic has no concrete field layout. Do not assume generic
                    // parameters are pointer-sized: they may be instantiated with value types.
                    field = null;
                }
                else
                {
                    // an inherited field exists on the base type but sits at the same offset in the
                    // derived layout, so the whole chain is searched
                    field = null;
                    for (var candidateOwner = genericOwner?.GenericType ?? owner; candidateOwner != null && field == null; candidateOwner = candidateOwner.BaseType)
                        field = candidateOwner.Fields.FirstOrDefault(f => f.IsStatic == (staticOwner != null)
                            && (f.Attributes & FieldAttributes.Literal) == 0 // consts have no storage but their metadata offset is 0, which would match
                            && f.BackingData?.FieldOffset == memory.Addend);
                }

                IReadOnlyList<FieldAnalysisContext>? fieldPath = field == null
                    ? TryResolveNestedFieldPath(genericOwner?.GenericType ?? owner, staticOwner != null, memory.Addend)
                    : [field];

                if (fieldPath == null)
                    continue;

                // make sure we have a full GIT for field access. open type is bad.
                if (genericOwner != null)
                {
                    // Nested generic layouts still need a real layout calculator. Keep the old exact-field
                    // behaviour, but do not guess a path through an open generic value type.
                    if (fieldPath.Count != 1)
                        continue;

                    fieldPath = [new ConcreteGenericFieldAnalysisContext(fieldPath[0], genericOwner)];
                }

                var fieldReference = new FieldReference(fieldPath, local, (int)memory.Addend);
                if (addressOf != null)
                {
                    addressOf.Target = fieldReference;
                    instruction.SetOperand(i, addressOf);
                }
                else
                    instruction.SetOperand(i, fieldReference);
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// Resolves an absolute native offset into a path through one or more embedded value-type fields.
    /// Exact top-level matches are handled by the caller; this routine intentionally refuses reference
    /// fields, enums, open generic layouts, ambiguous paths, and offsets that cross the next sibling field.
    /// </summary>
    private static IReadOnlyList<FieldAnalysisContext>? TryResolveNestedFieldPath(TypeAnalysisContext owner, bool isStatic, long targetOffset)
    {
        var candidates = StorageFields(owner, isStatic).ToList();
        var matches = new List<IReadOnlyList<FieldAnalysisContext>>();

        foreach (var root in candidates)
        {
            var rootOffset = root.Offset;
            if (rootOffset < 0 || rootOffset >= targetOffset || !CanContainNestedFields(root.FieldType))
                continue;

            // Without a native size for every arbitrary struct, the next sibling is the safest upper
            // bound available. This prevents a preceding struct from claiming bytes belonging to it.
            var nextSiblingOffset = candidates
                .Where(f => f.Offset > rootOffset)
                .Select(f => (long)f.Offset)
                .DefaultIfEmpty(long.MaxValue)
                .Min();
            if (targetOffset >= nextSiblingOffset)
                continue;

            var visited = new HashSet<TypeAnalysisContext>();
            if (TryResolveValueTypePath(root.FieldType, targetOffset - rootOffset, visited, 0) is { } nested)
                matches.Add(new[] { root }.Concat(nested).ToArray());
        }

        return matches.Count == 1 ? matches[0] : null;
    }

    private static IReadOnlyList<FieldAnalysisContext>? TryResolveValueTypePath(
        TypeAnalysisContext owner,
        long targetOffset,
        HashSet<TypeAnalysisContext> visited,
        int depth)
    {
        const int maxDepth = 16;
        if (depth >= maxDepth || !visited.Add(owner))
            return null;

        try
        {
            var fields = StorageFields(owner, false).ToList();
            var exact = fields.Where(f => f.Offset == targetOffset).ToList();
            if (exact.Count == 1)
                return [exact[0]];
            if (exact.Count > 1)
                return null;

            var matches = new List<IReadOnlyList<FieldAnalysisContext>>();
            foreach (var field in fields)
            {
                var fieldOffset = field.Offset;
                if (fieldOffset < 0 || fieldOffset >= targetOffset || !CanContainNestedFields(field.FieldType))
                    continue;

                var nextSiblingOffset = fields
                    .Where(f => f.Offset > fieldOffset)
                    .Select(f => (long)f.Offset)
                    .DefaultIfEmpty(long.MaxValue)
                    .Min();
                if (targetOffset >= nextSiblingOffset)
                    continue;

                if (TryResolveValueTypePath(field.FieldType, targetOffset - fieldOffset, visited, depth + 1) is { } nested)
                    matches.Add(new[] { field }.Concat(nested).ToArray());
            }

            return matches.Count == 1 ? matches[0] : null;
        }
        finally
        {
            visited.Remove(owner);
        }
    }

    private static bool CanContainNestedFields(TypeAnalysisContext type) =>
        type.IsValueType && !type.IsEnumType && type is not GenericInstanceTypeAnalysisContext;

    private static IEnumerable<FieldAnalysisContext> StorageFields(TypeAnalysisContext owner, bool isStatic)
    {
        for (var candidateOwner = owner; candidateOwner != null; candidateOwner = candidateOwner.BaseType)
            foreach (var field in candidateOwner.Fields)
                if (field.IsStatic == isStatic
                    && (field.Attributes & FieldAttributes.Literal) == 0
                    && field.Offset >= 0)
                    yield return field;
    }

    private static void ResolveCalls(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            if (block.BlockType != BlockType.Call && block.BlockType != BlockType.TailCall)
                continue;

            var callInstruction = block.Instructions[^1];
            if (callInstruction.Operands[0] is not Immediate dest)
                continue;

            var target = dest.UnsignedValue;

            var keyFunctionAddresses = method.AppContext.GetOrCreateKeyFunctionAddresses();

            if (keyFunctionAddresses.IsKeyFunctionAddress(target))
            {
                HandleKeyFunction(method.AppContext, callInstruction, target, keyFunctionAddresses);

                if (target == keyFunctionAddresses.il2cpp_codegen_initialize_runtime_metadata_inline
                    && callInstruction is { OpCode: OpCode.Call, Operands: [_, var initResult, var handle, ..] })
                {
                    callInstruction.OpCode = OpCode.Move;
                    callInstruction.SetOperands(initResult, handle);
                }

                continue;
            }

            //Non-key function call. Try to find a single match
            if (!method.AppContext.MethodsByAddress.TryGetValue(target, out var targetMethods))
            {
                // Not a managed method at all. It may be one of the runtime helpers built around an exception
                // type, which either throw it themselves or build it and hand it back for the caller to raise.
                if (ThrowHelperRecovery.GetThrownException(method.AppContext, target) is { } thrown)
                {
                    if (callInstruction.Destination is LocalVariable produced && method.ControlFlowGraph!.Instructions.Any(i => i.Sources.Any(s => ReferenceEquals(s, produced))))
                    {
                        callInstruction.OpCode = OpCode.Newobj;
                        callInstruction.SetOperands(produced, thrown);
                    }
                    else
                    {
                        callInstruction.OpCode = OpCode.Throw;
                        callInstruction.SetOperands(thrown);
                    }

                    continue;
                }

                // Otherwise it may be one of the raisers, which throw the exception they are given
                var raisedIndex = callInstruction.OpCode == OpCode.CallVoid ? 1 : 2;

                if (callInstruction.Operands.Count > raisedIndex && ThrowHelperRecovery.IsExceptionRaiser(method.AppContext, target))
                {
                    var raised = callInstruction.Operands[raisedIndex];

                    callInstruction.OpCode = OpCode.Throw;
                    callInstruction.SetOperands(raised);
                }

                continue;
            }

            // Duplicated/Shared method bodies are resolved later in ResolveCallsViaMethodInfo/ResolveAmbiguousCalls.
            if (targetMethods is not [{ } singleTargetMethod])
                continue;

            callInstruction.SetOperand(0, singleTargetMethod);
            singleTargetMethod.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(callInstruction, singleTargetMethod);
        }

        method.ControlFlowGraph.MergeCallBlocks();
    }

    /// <summary>
    /// Resolves calls whose address maps to more than one method by matching the receiver's known
    /// type against the candidates' declaring types. Runs inside the type/field fixpoint and so
    /// re-fires as receivers become typed - a resolved call types its return value, which can type
    /// the receiver of a further call. Returns whether any call was resolved this pass.
    ///
    /// Conservative by design: it commits only when exactly one non-static candidate's declaring
    /// type matches the receiver's type. Anything still untyped or ambiguous is left for a later
    /// pass, or left unresolved - it never guesses.
    /// </summary>
    public static bool ResolveAmbiguousCalls(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (!instruction.IsCall)
                continue;

            // A resolved call's target is a method/key-function name; only unresolved ones are still numeric.
            if (instruction.Operands[0] is not Immediate target)
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue(target.UnsignedValue, out var candidates) || candidates.Count < 2)
                continue;

            // e.g. string.Equals and string.op_Equality, identical params, instance type, and bodies are shared
            // we can't differentiate which is being called but it doesn't matter
            if (AreInterchangeable(candidates))
            {
                var preferred = PreferredOf(candidates);
                instruction.SetOperand(0, preferred);
                preferred.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, preferred);
                changed = true;
                continue;
            }

            // Component.GetComponent<T>() uses one shared native body without a MethodInfo
            // argument. Its managed destination is the only call-site value that identifies T.
            // Keep this recovery specific to that exact framework method; applying the same
            // inference to arbitrary generic-sharing bodies is not proven safe.
            if (TryResolveComponentGetComponentByReturnType(instruction, candidates) is { } genericMatch)
            {
                instruction.SetOperand(0, genericMatch);
                genericMatch.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, genericMatch);
                changed = true;
                continue;
            }

            if (GetReceiverInfo(instruction) is not { } receiver)
                continue;

            // Prefer picking base ctor if we are a ctor
            var callerIsCtor = method.Name == ".ctor" && receiver.IsThis;

            // Handle methods with shared bodies
            var match = default(MethodAnalysisContext);

            for (var type = receiver.Type; type != null && match == null; type = type.BaseType)
            {
                var matches = candidates.Where(c => !c.IsStatic && IsSameType(c.DeclaringType, type)).ToList();

                if (matches.Count > 1 && callerIsCtor)
                    matches = matches.Where(c => c.Name == ".ctor").ToList();

                if (matches.Count > 1)
                    break;

                match = matches.SingleOrDefault();
            }

            if (match == null)
                continue;

            instruction.SetOperand(0, match);
            match.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, match);
            changed = true;
        }

        return changed;
    }

    internal static MethodAnalysisContext? TryResolveComponentGetComponentByReturnType(
        Instruction call,
        IReadOnlyList<MethodAnalysisContext> candidates)
    {
        if (call.OpCode != OpCode.Call
            || call.Destination is not LocalVariable { Type: { } resultType }
            || candidates.Count < 2)
            return null;

        var sharedBase = BaseMethodOf(candidates[0]);
        if (!IsComponentGetComponentDefinition(sharedBase))
            return null;

        var resultIsComponent = false;
        for (var type = resultType; type != null; type = type.BaseType)
        {
            if (!IsSameType(type, sharedBase.DeclaringType!))
                continue;

            resultIsComponent = true;
            break;
        }

        if (!resultIsComponent)
            return null;

        foreach (var candidate in candidates)
            if (!ReferenceEquals(BaseMethodOf(candidate), sharedBase))
                return null;

        var matches = candidates.Where(candidate => IsSameType(candidate.ReturnType, resultType)).ToList();
        if (matches.Count == 1)
            return matches[0];

        // Reference-type generic sharing often records only the open definition plus an Object
        // representative, even though callers instantiate many different reference types. The
        // destination can reconstruct an omitted instantiation only when the method has one generic
        // parameter and returns that exact parameter. No other generic argument is then guessed.
        if (matches.Count == 0
            && sharedBase.DeclaringType?.GenericParameters.Count == 0
            && sharedBase.GenericParameters is [{ } soleParameter]
            && ReferenceEquals(sharedBase.ReturnType, soleParameter))
            return sharedBase.MakeGenericInstanceMethod(resultType);

        return null;
    }

    private static bool IsComponentGetComponentDefinition(MethodAnalysisContext method) =>
        method is
        {
            Name: "GetComponent",
            IsStatic: false,
            DeclaringType.FullName: "UnityEngine.Component",
            DeclaringType.DeclaringAssembly.Name: "UnityEngine.CoreModule",
            Parameters.Count: 0,
            GenericParameters: [{ } soleParameter]
        }
        && ReferenceEquals(method.ReturnType, soleParameter);

    private static bool AreInterchangeable(List<MethodAnalysisContext> candidates)
    {
        var first = candidates[0];

        return candidates.All(c => c.IsStatic == first.IsStatic
            && ReferenceEquals(c.DeclaringType, first.DeclaringType)
            && ReferenceEquals(c.ReturnType, first.ReturnType)
            && c.Parameters.Count == first.Parameters.Count
            && SameParameterTypes(c, first));
    }

    private static bool SameParameterTypes(MethodAnalysisContext a, MethodAnalysisContext b)
    {
        for (var i = 0; i < a.Parameters.Count; i++)
        {
            if (!ReferenceEquals(a.Parameters[i].ParameterType, b.Parameters[i].ParameterType))
                return false;
        }

        return true;
    }

    // Prefer operators if possible
    private static MethodAnalysisContext PreferredOf(List<MethodAnalysisContext> candidates) =>
        candidates.FirstOrDefault(c => c.Name.StartsWith("op_")) ?? candidates[0];

    // The receiver ('this') of a call is the first integer-slot argument: operand 1 for CallVoid
    // (after the target), operand 2 for Call (after the target and the return value).
    // A value type receiver is passed byref, so it arrives as an AddressOf over the local.
    private static LocalVariable? GetReceiver(Instruction call)
    {
        var index = call.OpCode == OpCode.CallVoid ? 1 : 2;

        return index < call.Operands.Count
            ? call.Operands[index] switch
            {
                LocalVariable local => local,
                AddressOf { Target: LocalVariable addressed } => addressed,
                _ => null
            }
            : null;
    }

    private static (TypeAnalysisContext Type, bool IsThis)? GetReceiverInfo(Instruction call)
    {
        var index = call.OpCode == OpCode.CallVoid ? 1 : 2;
        if (index >= call.Operands.Count)
            return null;

        return call.Operands[index] switch
        {
            LocalVariable { Type: { } type } local => (type, local.IsThis),
            AddressOf { Target: LocalVariable { Type: { } type } local } => (type, local.IsThis),
            FieldReference field => (field.Field.FieldType, false),
            AddressOf { Target: FieldReference field } => (field.Field.FieldType, false),
            _ => null,
        };
    }

    // Concrete generic method contexts build their declaring type fresh rather than via the
    // GetOrCreate cache, so generic instances also need comparing structurally.
    // TODO Fix this, concrete generic methods should use GetOrCreate
    private static bool IsSameType(TypeAnalysisContext? a, TypeAnalysisContext? b)
    {
        if (ReferenceEquals(a, b))
            return true;

        if (a is not GenericInstanceTypeAnalysisContext leftInstance
            || b is not GenericInstanceTypeAnalysisContext rightInstance
            || !ReferenceEquals(leftInstance.GenericType, rightInstance.GenericType)
            || leftInstance.GenericArguments.Count != rightInstance.GenericArguments.Count)
            return false;

        for (var i = 0; i < leftInstance.GenericArguments.Count; i++)
        {
            if (!IsSameType(leftInstance.GenericArguments[i], rightInstance.GenericArguments[i]))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves any Call (theoretically should always be a CallVoid) target directly after a Newobj to a constructor call.
    /// </summary>
    public static bool ResolveConstructorCalls(MethodAnalysisContext method)
    {
        var definitions = new Dictionary<LocalVariable, Instruction>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
            if (instruction.Destination is LocalVariable definition)
                definitions[definition] = instruction;

        var changed = false;

        foreach (var instruction in method.ControlFlowGraph.Instructions)
        {
            if (!instruction.IsCall || instruction.Operands[0] is not Immediate callTarget)
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue(callTarget.UnsignedValue, out var candidates))
                continue;

            if (GetReceiver(instruction) is not { } receiver || AllocatedType(receiver, definitions) is not { } allocatedType)
                continue;

            var constructor = candidates.FirstOrDefault(c => !c.IsStatic && c.Name == ".ctor" && ReferenceEquals(c.DeclaringType, allocatedType))
                              ?? FindConstructorForSharedBody(allocatedType, candidates);
            if (constructor == null)
                continue;

            instruction.SetOperand(0, constructor);
            constructor.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, constructor);
            changed = true;
        }

        return changed;
    }

    private static MethodAnalysisContext? FindConstructorForSharedBody(TypeAnalysisContext allocatedType, List<MethodAnalysisContext> candidates)
    {
        var candidateParamCounts = new HashSet<int>(candidates
            .Where(c => c is { IsStatic: false, Name: ".ctor" })
            .Select(c => c.Parameters.Count));

        if (candidateParamCounts.Count == 0)
            return null;

        var definition = allocatedType is GenericInstanceTypeAnalysisContext genericInstance ? genericInstance.GenericType : allocatedType;
        var matches = definition.Methods
            .Where(m => m is { IsStatic: false, Name: ".ctor" } && candidateParamCounts.Contains(m.Parameters.Count))
            .ToList();

        if (matches is not [{ } match])
            return null;

        return allocatedType is GenericInstanceTypeAnalysisContext instance
            ? new ConcreteGenericMethodAnalysisContext(match, instance.GenericArguments, [])
            : match;
    }

    // Follow SSA copies from a local back to the Newobj that produced the value
    private static TypeAnalysisContext? AllocatedType(LocalVariable local, Dictionary<LocalVariable, Instruction> definitions)
    {
        var visited = new HashSet<LocalVariable>();

        while (visited.Add(local) && definitions.TryGetValue(local, out var definition))
        {
            switch (definition.OpCode)
            {
                case OpCode.Newobj:
                    return (definition.Operands[0] as LocalVariable)?.Type;
                case OpCode.Move when definition.Operands[1] is LocalVariable source:
                    local = source;
                    continue;
            }

            break;
        }

        return null;
    }

    /// <summary>
    /// Resolves calls whose address maps to more than one method by reading the runtime
    /// <c>MethodInfo*</c> the caller passes in, if there is one.
    /// </summary>
    public static bool ResolveCallsViaMethodInfo(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (!instruction.IsCall)
                continue;

            if (instruction.Operands[0] is not Immediate target)
                //Already resolved
                continue;

            if (GetMethodInfoArgument(instruction) is not { RepresentedMethod: { } representedMethod })
                //No MethodInfo to work with
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue(target.UnsignedValue, out var candidates))
            {
                // Some shared generic bodies aren't in the address map at all (todo investigate?).
                // Il2cpp still passes the concrete MethodInfo as the hidden final parameter, so we can use a methodof there if we have one.
                // However, make sure it isn't our OWN hidden MethodInfo arg, because that would turn all unknown calls into recursion
                if (ReferenceEquals(representedMethod, method))
                    continue;

                var firstArg = instruction.OpCode == OpCode.CallVoid ? 1 : 2;
                var hiddenParamIndex = firstArg
                    + (representedMethod.AppContext.InstructionSet.CallingConventionResolver?.ReturnsViaHiddenBuffer(representedMethod) == true ? 1 : 0)
                    + (representedMethod.IsStatic ? 0 : 1) + representedMethod.Parameters.Count;

                if (hiddenParamIndex >= instruction.Operands.Count
                    || AsMethodInfo(instruction.Operands[hiddenParamIndex]) == null)
                    continue;

                instruction.SetOperand(0, representedMethod);
                representedMethod.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, representedMethod);
                changed = true;
                continue;
            }

            if (candidates.Count < 2)
                continue;

            //Try to actually match on the method name so we don't just replace a call with something else.
            var representedBase = BaseMethodOf(representedMethod);
            if (!candidates.Any(candidate => ReferenceEquals(BaseMethodOf(candidate), representedBase)))
                continue;

            instruction.SetOperand(0, representedMethod);
            representedMethod.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, representedMethod);
            changed = true;
        }

        return changed;
    }

    // Offset of Il2CppClass::vtable, VirtualInvokeData entries of {methodPtr, MethodInfo*}.
    // TODO this is almost certainly not correct on every version
    private const long VTableOffset64 = 0x138;
    private const long VTableOffset32 = 0xC0;
    
    // Resolves virtual dispatch through <c>[klass + vtableOffset + slot * sizeof(VirtualInvokeData)]</c>
    // as long as the klass local's represented type is known.
    public static bool ResolveVirtualCalls(MethodAnalysisContext method)
    {
        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var vtableOffset = pointerSize == 8 ? VTableOffset64 : VTableOffset32;
        var invokeDataSize = 2L * pointerSize;
        var changed = false;

        var loads = new Dictionary<LocalVariable, MemoryOperand>();
        foreach (var instruction in method.ControlFlowGraph!.Instructions)
        {
            if (instruction.OpCode == OpCode.Move
                && instruction.Operands[0] is LocalVariable destination
                && instruction.Operands[1] is MemoryOperand { Index: null, Scale: 0 } load)
                loads[destination] = load;
        }

        foreach (var block in method.ControlFlowGraph.Blocks.ToList())
        {
            foreach (var instruction in block.Instructions.ToList())
            {
                if (instruction.OpCode is not (OpCode.IndirectCall or OpCode.IndirectJump))
                    continue;

                var isTailCall = instruction.OpCode == OpCode.IndirectJump;
                if (isTailCall && !ReferenceEquals(block.Instructions[^1], instruction))
                    continue;

                if (SlotLoad(instruction.Operands[0]) is not { } target
                    || target.Base is not LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: { } receiverType } } klassLocal)
                    continue;

                var offset = target.Addend - vtableOffset;
                if (offset < 0 || offset % invokeDataSize != 0)
                    continue;

                var slot = (int)(offset / invokeDataSize);
                if (ResolveVTableSlot(method.AppContext, receiverType, slot) is not { } resolved)
                    continue;

                var callingConventions = resolved.AppContext.InstructionSet.CallingConventionResolver;
                if (isTailCall
                    && (callingConventions == null
                        || !TailReturnTypesMatch(method, resolved)
                        || !callingConventions.HasRawArgumentLayout(instruction, resolved.AppContext)))
                    continue;

                var assembly = resolved.DeclaringType?.DeclaringAssembly ?? method.DeclaringType?.DeclaringAssembly;

                if (isTailCall)
                {
                    // ARM64 BR uses the same raw register payload as BLR, but the lifter's operand 1
                    // is only a placeholder use of X0. Materialize the managed result explicitly,
                    // then return it after the recovered virtual call.
                    var operands = new List<IOperand> { resolved };
                    if (!resolved.IsVoid)
                        operands.Add(new LocalVariable("virtualTailCallResult", callingConventions!.ReturnRegister(resolved)));

                    operands.AddRange(instruction.Operands.Skip(2));
                    instruction.SetOperands(operands);
                    instruction.OpCode = resolved.IsVoid ? OpCode.CallVoid : OpCode.Call;
                }
                else
                {
                    instruction.OpCode = OpCode.Call; // same operand layout as IndirectCall
                    instruction.SetOperand(0, resolved);
                }

                callingConventions?.RemapRawArguments(instruction, resolved);
                instruction.IsVirtualDispatch = true;

                // the MethodInfo field is also the same method, name it, for cleanliness and so it can
                // serve as a hidden final parameter if needed
                for (var i = 1; i < instruction.Operands.Count && assembly != null; i++)
                {
                    if (SlotLoad(instruction.Operands[i]) is { } methodInfoLoad
                        && ReferenceEquals(methodInfoLoad.Base, klassLocal)
                        && methodInfoLoad.Addend == target.Addend + pointerSize)
                        instruction.SetOperand(i, new RuntimeMethodInfoAnalysisContext(resolved, assembly));
                }

                if (isTailCall)
                {
                    var returnOperands = resolved.IsVoid
                        ? new List<IOperand>()
                        : [instruction.Operands[1]];
                    block.AddInstruction(new Instruction(-1, OpCode.Return, returnOperands));
                    block.CalculateBlockType();
                }

                changed = true;
            }
        }

        return changed;

        MemoryOperand? SlotLoad(IOperand operand) => operand switch
        {
            MemoryOperand { Index: null, Scale: 0 } inlined => inlined,
            LocalVariable local when loads.TryGetValue(local, out var load) => load,
            _ => null
        };
    }

    private static bool TailReturnTypesMatch(MethodAnalysisContext caller, MethodAnalysisContext callee)
        => caller.IsVoid == callee.IsVoid
           && (caller.IsVoid || IsSameType(caller.ReturnType, callee.ReturnType));

    private static MethodAnalysisContext? ResolveVTableSlot(ApplicationAnalysisContext appContext, TypeAnalysisContext type, int slot)
    {
        var definition = (type as GenericInstanceTypeAnalysisContext)?.GenericType.Definition ?? type.Definition;

        if (definition == null || slot >= definition.VtableCount)
            return null;

        if (appContext.ResolveContextForMethod(definition.VTable[slot]) is { } implementation)
            return implementation;

        // an abstract method has no implementation, try to resolve it
        for (var declarer = type; declarer != null; declarer = declarer.BaseType)
        {
            if (declarer.Methods.FirstOrDefault(m => m.Definition?.slot == slot) is { } declaration)
                return declaration;
        }

        return null;
    }

    private static MethodAnalysisContext BaseMethodOf(MethodAnalysisContext method) =>
        method is ConcreteGenericMethodAnalysisContext { BaseMethodContext: { } baseMethod } ? baseMethod : method;

    private static RuntimeMethodInfoAnalysisContext? GetMethodInfoArgument(Instruction call)
    {
        var firstArg = call.OpCode == OpCode.CallVoid ? 1 : 2;

        for (var i = call.Operands.Count - 1; i >= firstArg; i--)
        {
            if (AsMethodInfo(call.Operands[i]) is { } methodInfo)
                return methodInfo;
        }

        return null;
    }

    private static RuntimeMethodInfoAnalysisContext? AsMethodInfo(IOperand operand) =>
        operand switch
        {
            RuntimeMethodInfoAnalysisContext methodInfo => methodInfo,
            LocalVariable { Type: RuntimeMethodInfoAnalysisContext methodInfoLocal } => methodInfoLocal,
            _ => null
        };

    private static void HandleKeyFunction(ApplicationAnalysisContext appContext, Instruction instruction, ulong target, BaseKeyFunctionAddresses kFA)
    {
        var method = "";
        if (target == kFA.il2cpp_codegen_initialize_method || target == kFA.il2cpp_codegen_initialize_runtime_metadata)
        {
            if (appContext.MetadataVersion < 27)
            {
                method = nameof(kFA.il2cpp_codegen_initialize_method);
            }
            else
            {
                method = nameof(kFA.il2cpp_codegen_initialize_runtime_metadata);
            }
        }
        else
        {
            if (!kFA.TryGetKeyFunctionName(target, out var key))
                return;
            method = key;
        }

        if (method != "")
        {
            instruction.SetOperand(0, new StringLiteral(method));
        }
    }

    // Because of il2cpp fields (like cctor_finished_or_no_cctor) [local @ reg+offset] sometimes can't be resolved, but this works for now
    private static void ResolveGetter(MethodAnalysisContext method)
    {
        if (!method.Name.StartsWith("get_"))
            return;

        // Default get: Return [this @ reg+offset]
        var instructions = method.ControlFlowGraph!.Instructions;
        if (instructions.Count == 1)
        {
            var instr = instructions[0];

            if (instr.OpCode != OpCode.Return
                || instr.Operands.Count < 1
                || instr.Operands[0] is not MemoryOperand memory
                || memory.Index != null || memory.Scale != 0
                || memory.Base is not LocalVariable local)
                return;

            var fieldName = $"<{method.Name[4..]}>k__BackingField";

            var field = method.DeclaringType!.Fields.Find(f => f.Name == fieldName);
            if (field == null)
                return;

            instr.SetOperand(0, new FieldReference(field, local, (int)memory.Addend));
        }
    }
}
