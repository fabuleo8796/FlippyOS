using System;
using System.IO;
using System.Linq;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Dumps a .NET assembly as readable IL (one file per type) and extracts its embedded resources.
// usage: ILDump <dll> <outDir>
static class ILDump
{
    static int Main(string[] a)
    {
        var asm = AssemblyDefinition.ReadAssembly(a[0]);
        string outDir = a[1];
        Directory.CreateDirectory(Path.Combine(outDir, "types"));
        Directory.CreateDirectory(Path.Combine(outDir, "resources"));
        var index = new StringBuilder();
        index.AppendLine("Assembly: " + asm.FullName);
        foreach (var r in asm.MainModule.AssemblyReferences) index.AppendLine("  ref " + r.FullName);
        foreach (var res in asm.MainModule.Resources.OfType<EmbeddedResource>())
        {
            var bytes = res.GetResourceData();
            File.WriteAllBytes(Path.Combine(outDir, "resources", res.Name), bytes);
            index.AppendLine("  resource " + res.Name + " " + bytes.Length);
        }
        foreach (var t in asm.MainModule.GetTypes())
        {
            var sb = new StringBuilder();
            sb.AppendLine((t.IsInterface ? "interface " : t.IsEnum ? "enum " : t.IsValueType ? "struct " : "class ") + t.FullName + (t.BaseType != null ? " : " + t.BaseType.FullName : ""));
            foreach (var ca in t.CustomAttributes) sb.AppendLine("  [" + ca.AttributeType.Name + "(" + string.Join(", ", ca.ConstructorArguments.Select(x => Fmt(x.Value))) + ")]");
            foreach (var f in t.Fields) sb.AppendLine("  field " + (f.IsStatic ? "static " : "") + f.FieldType.FullName + " " + f.Name + (f.HasConstant ? " = " + Fmt(f.Constant) : ""));
            foreach (var p in t.Properties) sb.AppendLine("  prop " + p.PropertyType.FullName + " " + p.Name);
            foreach (var m in t.Methods)
            {
                sb.AppendLine();
                sb.AppendLine("  " + (m.IsStatic ? "static " : "") + m.ReturnType.FullName + " " + m.Name + "(" + string.Join(", ", m.Parameters.Select(p => p.ParameterType.FullName + " " + p.Name)) + ")");
                if (!m.HasBody) continue;
                if (m.Body.Variables.Count > 0) sb.AppendLine("    locals: " + string.Join(", ", m.Body.Variables.Select(v => "V" + v.Index + ":" + v.VariableType.Name)));
                foreach (var eh in m.Body.ExceptionHandlers) sb.AppendLine("    .try IL_" + eh.TryStart.Offset.ToString("x4") + " " + eh.HandlerType + " IL_" + eh.HandlerStart.Offset.ToString("x4"));
                foreach (var ins in m.Body.Instructions)
                    sb.AppendLine("    IL_" + ins.Offset.ToString("x4") + " " + ins.OpCode.Name + (ins.Operand != null ? " " + Op(ins.Operand) : ""));
            }
            index.AppendLine("  type " + t.FullName + " (" + t.Methods.Count + " methods)");
            string name = t.FullName.Replace('/', '+').Replace('<', '_').Replace('>', '_').Replace('`', '_');
            if (name.Length > 120) name = name.Substring(0, 120);
            File.WriteAllText(Path.Combine(outDir, "types", name + ".il"), sb.ToString());
        }
        File.WriteAllText(Path.Combine(outDir, "index.txt"), index.ToString());
        Console.WriteLine(index.ToString());
        return 0;
    }

    static string Op(object o)
    {
        switch (o)
        {
            case string s: return "\"" + s.Replace("\n", "\\n") + "\"";
            case Instruction i: return "IL_" + i.Offset.ToString("x4");
            case Instruction[] arr: return string.Join(",", arr.Select(i => "IL_" + i.Offset.ToString("x4")));
            case MethodReference m: return m.DeclaringType.FullName + "::" + m.Name + "(" + string.Join(",", m.Parameters.Select(p => p.ParameterType.Name)) + ")";
            case FieldReference f: return f.DeclaringType.Name + "::" + f.Name;
            case TypeReference t: return t.FullName;
            case VariableDefinition v: return "V" + v.Index;
            case ParameterDefinition p: return "arg:" + p.Name;
            default: return Fmt(o);
        }
    }

    static string Fmt(object o) => o == null ? "null" : o is string s ? "\"" + s + "\"" : Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture);
}
