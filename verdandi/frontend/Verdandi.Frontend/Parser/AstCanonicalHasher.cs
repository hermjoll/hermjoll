using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Verdandi.Frontend.Parser;

/// <summary>
/// Computes deterministic, alpha-normalized SHA-256 content hashes for Verdandi AST nodes.
/// Invariant under whitespace, comments, local-variable alpha-renaming, and dual-form handler syntax.
/// </summary>
public static class AstCanonicalHasher
{
    public static string HashDeclaration(TopLevelDecl decl)
    {
        ArgumentNullException.ThrowIfNull(decl);
        var sb = new StringBuilder(256);
        var env = new AlphaEnv();
        WriteDecl(sb, decl, env);
        return ComputeSha256Hex(sb.ToString());
    }

    public static string HashCompilationUnit(CompilationUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sb = new StringBuilder(256);
        var env = new AlphaEnv();
        var utf8Buf = new byte[1024];

        sb.Append("UNIT:");
        foreach (var imp in unit.Imports.OrderBy(static i => i.Path, StringComparer.Ordinal))
        {
            sb.Append("IMP(").Append(imp.Path).Append(',').Append(imp.Alias ?? string.Empty).Append(");");
        }

        AppendChunk(hasher, sb, ref utf8Buf);

        foreach (var decl in unit.Declarations)
        {
            sb.Clear();
            env.Reset();
            WriteDecl(sb, decl, env);
            sb.Append(';');
            AppendChunk(hasher, sb, ref utf8Buf);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static void AppendChunk(IncrementalHash hasher, StringBuilder sb, ref byte[] utf8Buf)
    {
        if (sb.Length == 0)
        {
            return;
        }

        foreach (var chunk in sb.GetChunks())
        {
            if (chunk.IsEmpty)
            {
                continue;
            }

            var maxBytes = Encoding.UTF8.GetMaxByteCount(chunk.Length);
            if (utf8Buf.Length < maxBytes)
            {
                utf8Buf = new byte[maxBytes];
            }

            var written = Encoding.UTF8.GetBytes(chunk.Span, utf8Buf);
            hasher.AppendData(utf8Buf.AsSpan(0, written));
        }
    }

    public static IReadOnlyDictionary<string, string> HashAllDeclarations(CompilationUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        var result = new Dictionary<string, string>(unit.Declarations.Count, StringComparer.Ordinal);
        var sb = new StringBuilder(256);
        var env = new AlphaEnv();
        foreach (var decl in unit.Declarations)
        {
            sb.Clear();
            env.Reset();
            WriteDecl(sb, decl, env);
            result[decl.Name] = ComputeSha256Hex(sb.ToString());
        }

        return result;
    }

    public static string HashUnitFromDeclarationHashes(
        CompilationUnit unit,
        IReadOnlyDictionary<string, string> declarationHashes)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(declarationHashes);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sb = new StringBuilder(256);
        sb.Append("UNIT:");
        foreach (var imp in unit.Imports.OrderBy(static i => i.Path, StringComparer.Ordinal))
        {
            sb.Append("IMP(").Append(imp.Path).Append(',').Append(imp.Alias ?? string.Empty).Append(");");
        }

        foreach (var decl in unit.Declarations)
        {
            if (declarationHashes.TryGetValue(decl.Name, out var h))
            {
                sb.Append(h).Append(';');
            }
        }

        var utf8Buf = new byte[1024];
        AppendChunk(hasher, sb, ref utf8Buf);
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static string ComputeSha256Hex(string canonicalText)
    {
        var bytes = Encoding.UTF8.GetBytes(canonicalText);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    private static void WriteDecl(StringBuilder sb, TopLevelDecl decl, AlphaEnv env)
    {
        switch (decl)
        {
            case StructDecl s:
                sb.Append(s.IsLinear ? "LSTRUCT:" : "STRUCT:").Append(s.Name);
                WriteWhere(sb, s.WhereParams, env);
                WriteNeeds(sb, s.NeedsClauses, env);
                sb.Append("{F:");
                foreach (var f in s.Fields)
                {
                    sb.Append(f.IsImmutable ? "let " : string.Empty).Append(f.Name).Append(':');
                    WriteType(sb, f.Type);
                    if (f.DefaultValue is not null)
                    {
                        sb.Append('=');
                        WriteExpr(sb, f.DefaultValue, env);
                    }

                    sb.Append(';');
                }

                sb.Append("A:");
                foreach (var a in s.TypeAliases)
                {
                    WriteDecl(sb, a, env);
                    sb.Append(';');
                }

                sb.Append("M:");
                foreach (var m in s.Methods)
                {
                    WriteDecl(sb, m, new AlphaEnv());
                    sb.Append(';');
                }

                sb.Append("I:");
                foreach (var impl in s.ImplementsBlocks)
                {
                    WriteType(sb, impl.InterfaceType);
                    sb.Append('{');
                    foreach (var m in impl.Methods)
                    {
                        WriteDecl(sb, m, new AlphaEnv());
                        sb.Append(';');
                    }

                    sb.Append('}');
                }

                sb.Append('}');
                break;

            case SingletonDecl sg:
                sb.Append(sg.IsLinear ? "LSINGLETON:" : "SINGLETON:").Append(sg.Name).Append("{F:");
                foreach (var f in sg.Fields)
                {
                    sb.Append(f.IsImmutable ? "let " : string.Empty).Append(f.Name).Append(':');
                    WriteType(sb, f.Type);
                    sb.Append(';');
                }

                sb.Append("M:");
                foreach (var m in sg.Methods)
                {
                    WriteDecl(sb, m, new AlphaEnv());
                    sb.Append(';');
                }

                sb.Append("I:");
                foreach (var impl in sg.ImplementsBlocks)
                {
                    WriteType(sb, impl.InterfaceType);
                    sb.Append('{');
                    foreach (var m in impl.Methods)
                    {
                        WriteDecl(sb, m, new AlphaEnv());
                        sb.Append(';');
                    }

                    sb.Append('}');
                }

                sb.Append('}');
                break;

            case InterfaceDecl iface:
                sb.Append("IFACE:").Append(iface.Name);
                WriteWhere(sb, iface.WhereParams, env);
                sb.Append('{');
                foreach (var a in iface.TypeAliases)
                {
                    WriteDecl(sb, a, env);
                    sb.Append(';');
                }

                foreach (var m in iface.Methods)
                {
                    WriteDecl(sb, m, new AlphaEnv());
                    sb.Append(';');
                }

                sb.Append('}');
                break;

            case EffectDecl eff:
                sb.Append("EFFECT:").Append(eff.Name);
                WriteWhere(sb, eff.WhereParams, env);
                sb.Append('{');
                foreach (var op in eff.Operations)
                {
                    sb.Append("OP:").Append(op.Name).Append('(');
                    foreach (var p in op.Parameters)
                    {
                        sb.Append(p.Name).Append(':');
                        WriteType(sb, p.Type);
                        sb.Append(',');
                    }

                    sb.Append(")->");
                    WriteType(sb, op.ReturnType);
                    sb.Append(';');
                }

                sb.Append('}');
                break;

            case ActorDecl act:
                sb.Append("ACTOR:").Append(act.Name);
                WriteWhere(sb, act.WhereParams, env);
                sb.Append("{F:");
                foreach (var f in act.Fields)
                {
                    sb.Append(f.IsImmutable ? "let " : string.Empty).Append(f.Name).Append(':');
                    WriteType(sb, f.Type);
                    sb.Append(';');
                }

                sb.Append("M:");
                foreach (var m in act.Methods)
                {
                    WriteDecl(sb, m, new AlphaEnv());
                    sb.Append(';');
                }

                sb.Append('}');
                break;

            case FuncDecl fn:
                sb.Append("FUNC:").Append(fn.Receiver).Append(':').Append(fn.Name).Append('(');
                foreach (var p in fn.Parameters)
                {
                    sb.Append(p.Name).Append(':');
                    WriteType(sb, p.Type);
                    sb.Append(',');
                }

                sb.Append(')');
                WriteWhere(sb, fn.WhereParams, env);
                WriteNeeds(sb, fn.NeedsClauses, env);
                sb.Append("->");
                if (fn.ReturnType is not null)
                {
                    WriteType(sb, fn.ReturnType);
                }
                else
                {
                    sb.Append("None");
                }

                if (fn.Effects.Count > 0)
                {
                    sb.Append(" DOES[");
                    var effStrings = new List<string>(fn.Effects.Count);
                    foreach (var e in fn.Effects)
                    {
                        var esb = new StringBuilder();
                        WriteType(esb, e);
                        effStrings.Add(esb.ToString());
                    }

                    effStrings.Sort(StringComparer.Ordinal);
                    sb.AppendJoin(',', effStrings);
                    sb.Append(']');
                }

                if (fn.ExternLasmTarget is not null)
                {
                    sb.Append(" EXTERN_LASM(").Append(fn.ExternLasmTarget).Append(')');
                }
                else if (fn.Body is not null)
                {
                    sb.Append('{');
                    env.PushScope();
                    WriteStmts(sb, fn.Body, env);
                    env.PopScope();
                    sb.Append('}');
                }

                break;

            case TypeAliasDecl alias:
                sb.Append("ALIAS:").Append(alias.Name);
                WriteWhere(sb, alias.WhereParams, env);
                sb.Append('=');
                WriteType(sb, alias.Target);
                break;
        }
    }

    private static void WriteWhere(StringBuilder sb, IReadOnlyList<WhereClauseItem> items, AlphaEnv env)
    {
        if (items.Count == 0)
        {
            return;
        }

        sb.Append(" WHERE[");
        foreach (var item in items)
        {
            switch (item)
            {
                case ValueWhereParam vp:
                    sb.Append(vp.Name).Append(':');
                    WriteType(sb, vp.ValueType);
                    break;
                case TypeWhereParam tp:
                    sb.Append(tp.Name);
                    if (tp.Bound is not null)
                    {
                        sb.Append("<:");
                        WriteType(sb, tp.Bound);
                    }
                    else
                    {
                        sb.Append(':').Append(tp.Kind);
                    }

                    break;
            }

            sb.Append(',');
        }

        _ = env;
        sb.Append(']');
    }

    private static void WriteNeeds(StringBuilder sb, IReadOnlyList<Expr> needs, AlphaEnv env)
    {
        if (needs.Count == 0)
        {
            return;
        }

        sb.Append(" NEEDS[");
        foreach (var n in needs)
        {
            WriteExpr(sb, n, env);
            sb.Append(',');
        }

        sb.Append(']');
    }

    private static void WriteType(StringBuilder sb, TypeExpr type)
    {
        switch (type)
        {
            case NamedTypeExpr named:
                sb.AppendJoin('.', named.Path);
                if (named.TypeArgs.Count > 0)
                {
                    sb.Append('[');
                    for (var i = 0; i < named.TypeArgs.Count; i++)
                    {
                        if (i > 0)
                        {
                            sb.Append(',');
                        }

                        var arg = named.TypeArgs[i];
                        if (arg.Name is not null)
                        {
                            sb.Append(arg.Name).Append('=');
                        }

                        if (arg.TypeValue is not null)
                        {
                            WriteType(sb, arg.TypeValue);
                        }
                        else if (arg.ValueExpr is not null)
                        {
                            WriteExpr(sb, arg.ValueExpr, new AlphaEnv());
                        }
                    }

                    sb.Append(']');
                }

                break;

            case UnionTypeExpr u:
                var uParts = new List<string>(u.Members.Count);
                foreach (var m in u.Members)
                {
                    var msb = new StringBuilder();
                    WriteType(msb, m);
                    uParts.Add(msb.ToString());
                }

                uParts.Sort(StringComparer.Ordinal);
                sb.Append('(').AppendJoin('|', uParts).Append(')');
                break;

            case IntersectionTypeExpr inter:
                var iParts = new List<string>(inter.Members.Count);
                foreach (var m in inter.Members)
                {
                    var msb = new StringBuilder();
                    WriteType(msb, m);
                    iParts.Add(msb.ToString());
                }

                iParts.Sort(StringComparer.Ordinal);
                sb.Append('(').AppendJoin('&', iParts).Append(')');
                break;

            case TupleTypeExpr tup:
                sb.Append("TUP(");
                for (var i = 0; i < tup.Elements.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    WriteType(sb, tup.Elements[i]);
                }

                sb.Append(')');
                break;

            case MutTypeExpr mut:
                sb.Append("MUT(");
                WriteType(sb, mut.Inner);
                sb.Append(')');
                break;

            case BorrowTypeExpr bor:
                sb.Append(bor.IsMutable ? "BORROW!(" : "BORROW(");
                WriteType(sb, bor.Inner);
                sb.Append(')');
                break;
        }
    }

    private static void WriteStmts(StringBuilder sb, IReadOnlyList<Stmt> stmts, AlphaEnv env)
    {
        foreach (var stmt in stmts)
        {
            WriteStmt(sb, stmt, env);
            sb.Append(';');
        }
    }

    private static void WriteStmt(StringBuilder sb, Stmt stmt, AlphaEnv env)
    {
        switch (stmt)
        {
            case LetStmt let:
                sb.Append(let.IsVar ? "VAR(" : "LET(");
                WriteExpr(sb, let.Initializer, env);
                sb.Append(")->");
                WriteBindPattern(sb, let.Pattern, env);
                if (let.TypeAnnotation is not null)
                {
                    sb.Append(':');
                    WriteType(sb, let.TypeAnnotation);
                }

                break;

            case AssignStmt assign:
                sb.Append("SET(");
                WriteExpr(sb, assign.Target, env);
                sb.Append('=');
                WriteExpr(sb, assign.Value, env);
                sb.Append(')');
                break;

            case RetStmt ret:
                sb.Append("RET(");
                if (ret.Value is not null)
                {
                    WriteExpr(sb, ret.Value, env);
                }

                sb.Append(')');
                break;

            case ExprStmt es:
                sb.Append("EXPR(");
                WriteExpr(sb, es.Expression, env);
                sb.Append(')');
                break;

            case IfStmt ifs:
                sb.Append("IF(");
                WriteExpr(sb, ifs.Condition, env);
                sb.Append("){");
                env.PushScope();
                WriteStmts(sb, ifs.ThenBranch, env);
                env.PopScope();
                sb.Append('}');
                foreach (var ei in ifs.ElsifBranches)
                {
                    sb.Append("ELSIF(");
                    WriteExpr(sb, ei.Condition, env);
                    sb.Append("){");
                    env.PushScope();
                    WriteStmts(sb, ei.Body, env);
                    env.PopScope();
                    sb.Append('}');
                }

                if (ifs.ElseBranch is not null)
                {
                    sb.Append("ELSE{");
                    env.PushScope();
                    WriteStmts(sb, ifs.ElseBranch, env);
                    env.PopScope();
                    sb.Append('}');
                }

                break;

            case MatchStmt m:
                sb.Append("MATCH(");
                WriteExpr(sb, m.Scrutinee, env);
                sb.Append("){");
                foreach (var c in m.Cases)
                {
                    env.PushScope();
                    sb.Append("CASE(");
                    WriteBindPattern(sb, c.Pattern, env);
                    sb.Append("){");
                    WriteStmts(sb, c.Body, env);
                    sb.Append('}');
                    env.PopScope();
                }

                sb.Append('}');
                break;

            case ForStmt f:
                sb.Append("FOR(");
                WriteExpr(sb, f.Iterable, env);
                sb.Append("){");
                env.PushScope();
                var loopId = env.Bind(f.Variable);
                sb.Append(loopId).Append(':');
                WriteStmts(sb, f.Body, env);
                env.PopScope();
                sb.Append('}');
                break;

            case WhileStmt w:
                sb.Append("WHILE(");
                WriteExpr(sb, w.Condition, env);
                sb.Append("){");
                env.PushScope();
                WriteStmts(sb, w.Body, env);
                env.PopScope();
                sb.Append('}');
                break;

            case BorrowStmt b:
                sb.Append(b.IsMutable ? "BORROW!(" : "BORROW(");
                WriteExpr(sb, b.Target, env);
                sb.Append("){");
                env.PushScope();
                var aliasId = env.Bind(b.Alias);
                sb.Append(aliasId).Append(':');
                WriteStmts(sb, b.Body, env);
                env.PopScope();
                sb.Append('}');
                break;

            case DeferStmt d:
                sb.Append(d.IsErrDefer ? "ERRDEFER{" : "DEFER{");
                env.PushScope();
                WriteStmts(sb, d.Body, env);
                env.PopScope();
                sb.Append('}');
                break;

            case LocalTypeAliasStmt la:
                WriteDecl(sb, la.Alias, env);
                break;
        }
    }

    private static void WriteBindPattern(StringBuilder sb, Pattern pattern, AlphaEnv env)
    {
        switch (pattern)
        {
            case IdentPattern ip:
                sb.Append(env.Bind(ip.Name));
                break;
            case WildcardPattern:
                sb.Append('_');
                break;
            case TuplePattern tp:
                sb.Append('(');
                for (var i = 0; i < tp.Elements.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    WriteBindPattern(sb, tp.Elements[i], env);
                }

                sb.Append(')');
                break;
            case TypedPattern typed:
                sb.Append(env.Bind(typed.Name)).Append(':');
                WriteType(sb, typed.Type);
                break;
            case TypeOnlyPattern typeOnly:
                WriteType(sb, typeOnly.Type);
                break;
        }
    }

    private static void WriteExpr(StringBuilder sb, Expr expr, AlphaEnv env)
    {
        switch (expr)
        {
            case IntLiteralExpr i:
                sb.Append("INT(");
                if (i.UnsignedValue.HasValue)
                {
                    sb.Append(i.UnsignedValue.Value.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    sb.Append(i.Value.ToString(CultureInfo.InvariantCulture));
                }

                if (i.TypeSuffix is not null)
                {
                    sb.Append(':').Append(i.TypeSuffix);
                }

                sb.Append(')');
                break;
            case FloatLiteralExpr f:
                sb.Append("FLT(").Append(f.Value.ToString("R", CultureInfo.InvariantCulture));
                if (f.TypeSuffix is not null)
                {
                    sb.Append(':').Append(f.TypeSuffix);
                }

                sb.Append(')');
                break;
            case StringLiteralExpr s:
                sb.Append("STR(").Append(s.Value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(s.Value).Append(')');
                break;
            case CharLiteralExpr c:
                sb.Append("CHR(").Append(((int)c.Value).ToString(CultureInfo.InvariantCulture)).Append(')');
                break;
            case BoolLiteralExpr b:
                sb.Append(b.Value ? "BOOL(1)" : "BOOL(0)");
                break;
            case IdentExpr id:
                sb.Append("ID(").Append(env.Lookup(id.Name)).Append(')');
                break;
            case UnaryExpr u:
                sb.Append("UN(").Append(u.Op).Append(',');
                WriteExpr(sb, u.Operand, env);
                sb.Append(')');
                break;
            case BinaryExpr bin:
                sb.Append("BIN(").Append(bin.Op).Append(',');
                WriteExpr(sb, bin.Left, env);
                sb.Append(',');
                WriteExpr(sb, bin.Right, env);
                sb.Append(')');
                break;
            case RangeExpr rng:
                sb.Append(rng.IsInclusive ? "RNGI(" : "RNGE(");
                WriteExpr(sb, rng.Start, env);
                sb.Append(',');
                WriteExpr(sb, rng.End, env);
                sb.Append(')');
                break;
            case CallExpr call:
                sb.Append("CALL(");
                WriteExpr(sb, call.Callee, env);
                sb.Append(';');
                foreach (var a in call.Arguments.OrderBy(static x => x.Name ?? string.Empty, StringComparer.Ordinal))
                {
                    sb.Append(a.Name ?? string.Empty).Append('=');
                    WriteExpr(sb, a.Value, env);
                    sb.Append(',');
                }

                sb.Append(')');
                break;
            case MemberAccessExpr ma:
                sb.Append("MEM(");
                WriteExpr(sb, ma.Target, env);
                sb.Append('.').Append(ma.Member).Append(')');
                break;
            case TupleIndexExpr ti:
                sb.Append("TIDX(");
                WriteExpr(sb, ti.Target, env);
                sb.Append('.').Append(ti.Index.ToString(CultureInfo.InvariantCulture)).Append(')');
                break;
            case TupleExpr tup:
                sb.Append("TUP(");
                for (var i = 0; i < tup.Elements.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    WriteExpr(sb, tup.Elements[i], env);
                }

                sb.Append(')');
                break;
            case ArrayLiteralExpr arr:
                sb.Append(arr.IsMutable ? "MARR(" : "ARR(");
                for (var i = 0; i < arr.Elements.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    WriteExpr(sb, arr.Elements[i], env);
                }

                sb.Append(')');
                break;
            case ArrayRepeatExpr rep:
                sb.Append(rep.IsMutable ? "MARR_REP(" : "ARR_REP(");
                WriteExpr(sb, rep.Value, env);
                sb.Append(';');
                WriteExpr(sb, rep.Count, env);
                sb.Append(')');
                break;
            case IndexExpr idx:
                sb.Append("IDX(");
                WriteExpr(sb, idx.Target, env);
                sb.Append('[');
                WriteExpr(sb, idx.Index, env);
                sb.Append("])");
                break;
            case StructConstructExpr sc:
                sb.Append(sc.IsMutable ? "MNEW(" : "NEW(");
                WriteType(sb, sc.StructType);
                sb.Append('{');
                foreach (var f in sc.Fields.OrderBy(static x => x.Name, StringComparer.Ordinal))
                {
                    sb.Append(f.Name).Append('=');
                    WriteExpr(sb, f.Value, env);
                    sb.Append(',');
                }

                sb.Append("})");
                break;
            case BorrowExpr be:
                sb.Append(be.IsMutable ? "BMUT(" : "BREF(");
                WriteExpr(sb, be.Target, env);
                sb.Append(')');
                break;
            case PerformExpr pf:
                sb.Append("PERF(").Append(pf.EffectName).Append('.').Append(pf.OpName).Append(';');
                foreach (var a in pf.Arguments.OrderBy(static x => x.Name ?? string.Empty, StringComparer.Ordinal))
                {
                    sb.Append(a.Name ?? string.Empty).Append('=');
                    WriteExpr(sb, a.Value, env);
                    sb.Append(',');
                }

                sb.Append(')');
                break;
            case HandleExpr h:
                sb.Append("HANDLE{");
                env.PushScope();
                WriteStmts(sb, h.Body, env);
                env.PopScope();
                sb.Append("}{");
                foreach (var c in h.Clauses)
                {
                    env.PushScope();
                    sb.Append("ON:").Append(c.EffectName).Append('.').Append(c.OpName).Append('(');
                    foreach (var p in c.ParamNames)
                    {
                        sb.Append(env.Bind(p)).Append(',');
                    }

                    sb.Append("){");
                    WriteStmts(sb, c.Body, env);
                    sb.Append('}');
                    env.PopScope();
                }

                sb.Append('}');
                break;
        }
    }

    private sealed class AlphaEnv
    {
        private readonly List<Dictionary<string, string>> _scopes = [];
        private int _nextId;

        public void Reset()
        {
            _scopes.Clear();
            _nextId = 0;
        }

        public void PushScope() => _scopes.Add(new Dictionary<string, string>(StringComparer.Ordinal));

        public void PopScope()
        {
            if (_scopes.Count > 0)
            {
                _scopes.RemoveAt(_scopes.Count - 1);
            }
        }

        public string Bind(string name)
        {
            if (_scopes.Count == 0)
            {
                PushScope();
            }

            var id = string.Format(CultureInfo.InvariantCulture, "${0}", _nextId++);
            _scopes[^1][name] = id;
            return id;
        }

        public string Lookup(string name)
        {
            for (var i = _scopes.Count - 1; i >= 0; i--)
            {
                if (_scopes[i].TryGetValue(name, out var id))
                {
                    return id;
                }
            }

            return name;
        }
    }
}
