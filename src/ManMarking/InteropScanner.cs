using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;

namespace ManMarking;

/// <summary>
/// Reads BepInEx's generated interop assemblies as metadata only (nothing is
/// loaded or executed) and lists types/members that look marking-related.
/// Shared by the plugin (runs in-game) and tools/InteropScan (runs offline).
/// </summary>
public static class InteropScanner
{
    // Types whose whole member list is worth seeing.
    static readonly Regex TypeRx = new(
        @"Mark|Opposition|Instruction",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Members worth listing even when the type name is unrelated.
    static readonly Regex MemberRx = new(
        @"Mark|Opposition",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly string[] SkipPrefixes =
    {
        "Il2Cppmscorlib", "Il2CppSystem", "UnityEngine", "Unity.", "Il2CppMono",
        "Il2CppInterop", "System.", "Newtonsoft",
    };

    const int MaxMembersPerType = 300;

    /// <summary>Decodes metadata signatures into readable type names (metadata only).</summary>
    sealed class SigProvider : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode t) => t.ToString().ToLowerInvariant();
        public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k)
        {
            var d = r.GetTypeDefinition(h);
            return Qual(r.GetString(d.Namespace), r.GetString(d.Name));
        }
        public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k)
        {
            var d = r.GetTypeReference(h);
            return Qual(r.GetString(d.Namespace), r.GetString(d.Name));
        }
        public string GetTypeFromSpecification(MetadataReader r, object? c, TypeSpecificationHandle h, byte k)
            => r.GetTypeSpecification(h).DecodeSignature(this, c);
        public string GetSZArrayType(string e) => e + "[]";
        public string GetArrayType(string e, ArrayShape s) => e + "[" + new string(',', s.Rank - 1) + "]";
        public string GetByReferenceType(string e) => "ref " + e;
        public string GetPointerType(string e) => e + "*";
        public string GetPinnedType(string e) => e;
        public string GetGenericInstantiation(string g, ImmutableArray<string> a) => $"{g}<{string.Join(",", a)}>";
        public string GetGenericMethodParameter(object? c, int i) => "!!" + i;
        public string GetGenericTypeParameter(object? c, int i) => "!" + i;
        public string GetFunctionPointerType(MethodSignature<string> s) => "fnptr";
        public string GetModifiedType(string m, string u, bool req) => u;
        static string Qual(string ns, string n) => string.IsNullOrEmpty(ns) ? n : $"{ns}.{n}";
    }

    static readonly SigProvider Sig = new();

    static string MethodSig(MetadataReader md, MethodDefinition m)
    {
        try
        {
            var s = m.DecodeSignature(Sig, null);
            var names = m.GetParameters().Select(h => md.GetParameter(h))
                .Where(p => p.SequenceNumber > 0).OrderBy(p => p.SequenceNumber)
                .Select(p => md.GetString(p.Name)).ToList();
            var ps = s.ParameterTypes.Select((t, i) => i < names.Count ? $"{t} {names[i]}" : t);
            var stat = m.Attributes.HasFlag(System.Reflection.MethodAttributes.Static) ? "static " : "";
            return $"{stat}{s.ReturnType} {md.GetString(m.Name)}({string.Join(", ", ps)})";
        }
        catch
        {
            return md.GetString(m.Name) + "(<sig?>)";
        }
    }

    static string ConstantValue(MetadataReader md, ConstantHandle h)
    {
        var c = md.GetConstant(h);
        var r = md.GetBlobReader(c.Value);
        object? v = c.TypeCode switch
        {
            ConstantTypeCode.Int32 => r.ReadInt32(),
            ConstantTypeCode.UInt32 => r.ReadUInt32(),
            ConstantTypeCode.Int64 => r.ReadInt64(),
            ConstantTypeCode.UInt64 => r.ReadUInt64(),
            ConstantTypeCode.Int16 => r.ReadInt16(),
            ConstantTypeCode.UInt16 => r.ReadUInt16(),
            ConstantTypeCode.Byte => r.ReadByte(),
            ConstantTypeCode.SByte => r.ReadSByte(),
            _ => null,
        };
        return v?.ToString() ?? "?";
    }

    static bool IsEnum(MetadataReader md, TypeDefinition td)
    {
        if (td.BaseType.IsNil || td.BaseType.Kind != HandleKind.TypeReference) return false;
        var br = md.GetTypeReference((TypeReferenceHandle)td.BaseType);
        return md.GetString(br.Name) == "Enum" && md.GetString(br.Namespace) == "System";
    }

    public static int Scan(string interopDir, string outFile,
                           string? typePattern = null, string? memberPattern = null,
                           string? assemblyPattern = null, string? signaturePattern = null)
    {
        var typeRx = typePattern == null ? TypeRx : new Regex(typePattern, RegexOptions.IgnoreCase);
        var memberRx = memberPattern == null ? MemberRx : new Regex(memberPattern, RegexOptions.IgnoreCase);
        var asmRx = assemblyPattern == null ? null : new Regex(assemblyPattern, RegexOptions.IgnoreCase);
        var sigRx = signaturePattern == null ? null : new Regex(signaturePattern, RegexOptions.IgnoreCase);
        if (!Directory.Exists(interopDir))
            throw new DirectoryNotFoundException($"Interop folder not found: {interopDir}");

        var sb = new StringBuilder();
        int hits = 0, assemblies = 0;

        foreach (var dll in Directory.EnumerateFiles(interopDir, "*.dll").OrderBy(p => p))
        {
            var asmName = Path.GetFileNameWithoutExtension(dll);
            if (SkipPrefixes.Any(asmName.StartsWith)) continue;
            if (asmRx != null && !asmRx.IsMatch(asmName)) continue;

            using var fs = File.OpenRead(dll);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) continue;
            var md = pe.GetMetadataReader();
            assemblies++;

            foreach (var th in md.TypeDefinitions)
            {
                var td = md.GetTypeDefinition(th);
                var name = md.GetString(td.Name);
                if (name.StartsWith("<")) continue; // compiler-generated
                var ns = md.GetString(td.Namespace);
                bool typeHit = typeRx.IsMatch(name);

                var members = new List<string>();
                // Enum values (constant fields): instruction IDs usually live here.
                if (IsEnum(md, td))
                    foreach (var fh in td.GetFields())
                    {
                        var fd = md.GetFieldDefinition(fh);
                        var ch = fd.GetDefaultValue();
                        if (ch.IsNil) continue;
                        var fn = md.GetString(fd.Name);
                        var val = ConstantValue(md, ch);
                        if (typeHit || memberRx.IsMatch(fn) || memberRx.IsMatch(val))
                            members.Add($"  E {fn} = {val}");
                    }
                else if (typeHit)
                    foreach (var fh in td.GetFields())
                    {
                        var fn = md.GetString(md.GetFieldDefinition(fh).Name);
                        if (!fn.StartsWith("NativeFieldInfoPtr_") && !fn.StartsWith("NativeMethodInfoPtr_"))
                            members.Add("  F " + fn);
                    }
                foreach (var ph in td.GetProperties())
                {
                    var pn = md.GetString(md.GetPropertyDefinition(ph).Name);
                    if (typeHit || memberRx.IsMatch(pn)) members.Add("  P " + pn);
                }
                foreach (var mh in td.GetMethods())
                {
                    var mdef = md.GetMethodDefinition(mh);
                    var mn = md.GetString(mdef.Name);
                    if (mn.StartsWith("<") || mn.StartsWith("get_") || mn.StartsWith("set_")) continue;
                    var sig = MethodSig(md, mdef);
                    // Signature mode: list only methods whose full signature matches.
                    if (sigRx != null ? sigRx.IsMatch(sig) : (typeHit || memberRx.IsMatch(mn)))
                        members.Add("  M " + sig);
                }

                if (sigRx != null) members.RemoveAll(x => !x.StartsWith("  M "));
                if ((sigRx != null || !typeHit) && members.Count == 0) continue;
                hits++;
                // Nested types have no namespace of their own; show Outer+Inner with the outer namespace.
                var outer = td;
                var chain = name;
                while (!outer.GetDeclaringType().IsNil)
                {
                    outer = md.GetTypeDefinition(outer.GetDeclaringType());
                    chain = md.GetString(outer.Name) + "+" + chain;
                }
                if (chain != name) ns = md.GetString(outer.Namespace);
                var full = string.IsNullOrEmpty(ns) ? chain : $"{ns}.{chain}";
                sb.AppendLine($"[{asmName}] {full}{(typeHit ? "  *" : "")}");
                var distinct = members.Distinct().ToList();
                foreach (var m in distinct.Take(MaxMembersPerType)) sb.AppendLine(m);
                if (distinct.Count > MaxMembersPerType)
                    sb.AppendLine($"  … {distinct.Count - MaxMembersPerType} more");
            }
        }

        var header = $"# InteropScanner {DateTime.Now:u} — {interopDir}\n" +
                     $"# {hits} matching types in {assemblies} assemblies (* = type name matched)\n";
        File.WriteAllText(outFile, header + sb);
        return hits;
    }
}
