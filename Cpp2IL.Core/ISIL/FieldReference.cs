using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.ISIL;

public class FieldReference : IOperand
{
    public IReadOnlyList<FieldAnalysisContext> FieldPath { get; }
    public FieldAnalysisContext RootField => FieldPath[0];
    // Kept as a public field for compatibility with existing Cpp2IL plugins.
    public FieldAnalysisContext Field;
    public bool IsStatic => RootField.IsStatic;
    public LocalVariable Local;
    public int Offset;

    public FieldReference(FieldAnalysisContext field, LocalVariable local, int offset)
        : this([field], local, offset)
    {
    }

    public FieldReference(IEnumerable<FieldAnalysisContext> fieldPath, LocalVariable local, int offset)
    {
        FieldPath = fieldPath.ToArray();
        if (FieldPath.Count == 0)
            throw new ArgumentException("A field reference must contain at least one field.", nameof(fieldPath));

        Field = FieldPath[^1];
        Local = local;
        Offset = offset;
    }

    public override string ToString()
    {
        var path = string.Join(".", FieldPath.Select(f => f.Name));
        return $"{Local.Name}.{path} ({Field.FieldType.FullName})";
    }
}
