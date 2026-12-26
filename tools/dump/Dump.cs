// Prints type signatures from an interop assembly. Usage: dump DLL list REGEX | dump DLL type REGEX
using System; using System.Linq; using System.Text.RegularExpressions; using Mono.Cecil;
static class P {
  static string N(TypeReference t) => t is GenericInstanceType g ? t.Name.Split('`')[0] + "<" + string.Join(",", g.GenericArguments.Select(N)) + ">" : t.Name;
  static System.Collections.Generic.IEnumerable<TypeDefinition> All(TypeDefinition t) => new[]{t}.Concat(t.NestedTypes.SelectMany(All));
  static void Main(string[] a) {
    var r = new Regex(a[2]);
    foreach (var t in ModuleDefinition.ReadModule(a[0]).Types.SelectMany(All).Where(t => r.IsMatch(t.FullName))) {
      Console.WriteLine($"{(t.IsEnum ? "enum" : "class")} {t.FullName} : {(t.BaseType == null ? "" : N(t.BaseType))}");
      if (a[1] == "list") continue;
      if (t.IsEnum) { Console.WriteLine("  " + string.Join(", ", t.Fields.Where(f => f.HasConstant).Select(f => f.Name + "=" + f.Constant))); continue; }
      foreach (var p in t.Properties) Console.WriteLine($"  P {(((p.GetMethod ?? p.SetMethod).IsStatic) ? "static " : "")}{N(p.PropertyType)} {p.Name}");
      foreach (var m in t.Methods.Where(m => !m.IsGetter && !m.IsSetter && m.Name != ".cctor")) Console.WriteLine($"  M {(m.IsStatic ? "static " : "")}{N(m.ReturnType)} {m.Name}({string.Join(", ", m.Parameters.Select(p => N(p.ParameterType) + " " + p.Name))})");
    }
  }
}
