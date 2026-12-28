using System.Text;

namespace EmuWarden;

/// <summary>一个词的内容现在能不能定：能；只差一个数（算术结果）；完全定不了（变量、命令替换、大括号展开等）。</summary>
enum Doubt { None, Number, Open }

/// <summary>命令里的一个词。Text 已去掉引号，变量和命令替换的位置放一个 <see cref="ShellSyntax.Hole"/>。</summary>
readonly record struct ShellWord(string Text, Doubt Doubt = Doubt.None)
{
    /// <summary>不全是字面量，真实内容要到设备上才知道。</summary>
    public bool Dynamic => Doubt != Doubt.None;
    /// <summary>可能变成任何东西，包括一个选项、好几个词。</summary>
    public bool Open => Doubt == Doubt.Open;
}

readonly record struct ShellRedirect(string Op, ShellWord Target);

/// <summary>一条简单命令：不含任何连接符，只有词和重定向。</summary>
sealed class ShellSegment
{
    public List<ShellWord> Words { get; } = new();
    public List<ShellRedirect> Redirects { get; } = new();
}

/// <summary>
/// 把一整条 shell 命令按语法拆成一条条简单命令：认引号、转义、注释、; &amp; &amp;&amp; || | 换行、重定向、
/// 子 shell、if / for / while，命令替换（$() 和反引号）里的命令也一并拆出来。
/// 只拆不执行，也不展开变量。拆不明白（引号没闭合、here 文档、case、函数定义等）返回 null，由调用方从严处理。
/// </summary>
sealed class ShellSyntax
{
    internal const char Hole = '\uFFFC', NumberHole = '\uFFFB';
    const int MaxDepth = 16, MaxNest = 64;   // 命令替换一层层套；${${${… 和引号互相套。超过就当看不懂，免得把栈撑爆

    static readonly HashSet<string> Skipped = new() { "if", "then", "else", "elif", "fi", "while", "until", "do", "done", "{", "}", "!" };
    static readonly HashSet<string> Unsupported = new() { "case", "esac", "function", "select", "[[" };

    readonly string _s;
    readonly List<ShellSegment> _all;
    readonly int _depth;
    int _i, _nest;

    ShellSyntax(string text, List<ShellSegment> all, int depth) => (_s, _all, _depth) = (text, all, depth);

    public static List<ShellSegment> Split(string script)
    {
        var all = new List<ShellSegment>();
        return new ShellSyntax(script, all, 0).Commands(nested: false) ? all : null;
    }

    bool End => _i >= _s.Length;
    char Peek(int ahead = 0) => _i + ahead < _s.Length ? _s[_i + ahead] : '\0';

    /// <summary>一串命令，读到结尾；nested 时读到配对的右括号。</summary>
    bool Commands(bool nested)
    {
        if (_depth > MaxDepth) return false;
        var seg = new ShellSegment();
        void Finish()
        {
            if (seg.Words.Count > 0 || seg.Redirects.Count > 0) _all.Add(seg);
            seg = new ShellSegment();
        }

        while (true)
        {
            SkipBlanks();
            if (End) { Finish(); return !nested; }
            char c = Peek();
            switch (c)
            {
                case '#':
                    while (!End && Peek() != '\n') _i++;
                    continue;
                case ';':
                    if (Peek(1) == ';') return false;
                    goto case '\n';
                case '\n':
                    _i++;
                    Finish();
                    continue;
                case '&' when Peek(1) == '>':
                    // 有的 shell 当「全部重定向」，有的当「放后台，再来一条重定向」，后面跟的词就成了另一条命令
                    return false;
                case '&':
                    _i += Peek(1) == '&' ? 2 : 1;
                    Finish();
                    continue;
                case '|':
                    _i += Peek(1) is '|' or '&' ? 2 : 1;
                    Finish();
                    continue;
                case '(':
                    // 函数定义、数组、算术命令都不认；子 shell 里的命令照常拆
                    if (seg.Words.Count > 0 || Peek(1) == '(') return false;
                    _i++;
                    if (!Nested()) return false;
                    continue;
                case ')':
                    if (!nested) return false;
                    _i++;
                    Finish();
                    return true;
                case '<' or '>':
                    if (!Redirect(seg)) return false;
                    continue;
            }

            if (!Word(out var word, out bool bare)) return false;
            if (bare && Peek() is '<' or '>' && word.Text.All(char.IsAsciiDigit))
            {
                if (!Redirect(seg)) return false;   // 前面的数字是文件号
                continue;
            }
            if (bare && seg.Words.Count == 0)
            {
                if (Unsupported.Contains(word.Text)) return false;
                if (Skipped.Contains(word.Text)) continue;
            }
            seg.Words.Add(word);
        }
    }

    /// <summary>括号里的命令，左括号已经读掉。</summary>
    bool Nested()
    {
        var inner = new ShellSyntax(_s, _all, _depth + 1) { _i = _i, _nest = _nest };
        if (!inner.Commands(nested: true)) return false;
        _i = inner._i;
        return true;
    }

    void SkipBlanks()
    {
        while (!End && (Peek() is ' ' or '\t' || Peek() == '\\' && Peek(1) == '\n'))
            _i += Peek() == '\\' ? 2 : 1;
    }

    bool Redirect(ShellSegment seg)
    {
        string op = null;
        foreach (var candidate in new[] { "<<<", "<<", "<>", "<&", "<", ">>", ">|", ">&", ">" })
            if (string.CompareOrdinal(_s, _i, candidate, 0, candidate.Length) == 0) { op = candidate; break; }
        if (op is null or "<<") return false;   // here 文档不认
        _i += op.Length;
        SkipBlanks();
        if (End || Peek() is '(' || !Word(out var target, out _) || target.Text.Length == 0) return false;
        seg.Redirects.Add(new(op, target));
        return true;
    }

    /// <param name="bare">整个词没用引号、转义和变量：只有这种才可能是关键字或文件号。</param>
    bool Word(out ShellWord word, out bool bare)
    {
        var text = new StringBuilder();
        var doubt = Doubt.None;
        bare = true;
        word = default;
        while (!End && Peek() is not (' ' or '\t' or '\n' or ';' or '&' or '|' or '<' or '>' or '(' or ')'))
        {
            char c = _s[_i++];
            if (c is '\\' or '\'' or '"' or '$' or '`') bare = false;
            switch (c)
            {
                case '\\':
                    if (End) text.Append(c);
                    else if (_s[_i++] is var next && next != '\n') text.Append(next);
                    break;
                case '\'':
                    int close = _s.IndexOf('\'', _i);
                    if (close < 0) return false;
                    while (_i < close) Plain(text, ref doubt, _s[_i++]);
                    _i++;
                    break;
                case '"':
                    if (!Quoted(text, ref doubt)) return false;
                    break;
                case '$':
                    if (!Dollar(text, ref doubt, quoted: false)) return false;
                    break;
                case '`':
                    if (!Backtick(text, ref doubt, quoted: false)) return false;
                    break;
                case '{' when Peek() != '}':
                    Raise(ref doubt, Doubt.Open);   // {a,b} 会展开成好几个词
                    text.Append(c);
                    break;
                default:
                    Plain(text, ref doubt, c);
                    break;
            }
        }
        word = new(text.ToString(), doubt);
        return true;
    }

    static void Raise(ref Doubt doubt, Doubt to) { if (doubt < to) doubt = to; }

    static void Unknown(StringBuilder text, ref Doubt doubt, Doubt how = Doubt.Open) => Plain(text, ref doubt, how == Doubt.Number ? NumberHole : Hole);

    /// <summary>普通字符。外层已经替换过一遍的脚本（sh -c "…"）里会带着占位符，隔着引号也认。</summary>
    static void Plain(StringBuilder text, ref Doubt doubt, char c)
    {
        text.Append(c);
        if (c == Hole) Raise(ref doubt, Doubt.Open);
        else if (c == NumberHole) Raise(ref doubt, Doubt.Number);
    }

    /// <summary>双引号里的内容，左引号已经读掉。</summary>
    bool Quoted(StringBuilder text, ref Doubt doubt)
    {
        while (!End)
        {
            char c = _s[_i++];
            switch (c)
            {
                case '"': return true;
                case '\\' when Peek() is '$' or '`' or '"' or '\\': text.Append(_s[_i++]); break;
                case '\\' when Peek() == '\n': _i++; break;
                case '$': if (!Dollar(text, ref doubt, quoted: true)) return false; break;
                case '`': if (!Backtick(text, ref doubt, quoted: true)) return false; break;
                default: Plain(text, ref doubt, c); break;
            }
        }
        return false;
    }

    /// <summary>$ 已经读掉：命令替换、算术、${}、变量，或就是一个美元符号。</summary>
    bool Dollar(StringBuilder text, ref Doubt doubt, bool quoted)
    {
        if (++_nest > MaxNest) return false;
        bool ok = Expansion(text, ref doubt, quoted);
        _nest--;
        return ok;
    }

    bool Expansion(StringBuilder text, ref Doubt doubt, bool quoted)
    {
        char c = Peek();
        if (c == '\\' && Peek(1) == '\n') return false;   // 续行把 $ 和后面的括号接起来
        if (c == '(')
        {
            _i++;
            bool number = Peek() == '(';
            Unknown(text, ref doubt, number ? Doubt.Number : Doubt.Open);
            if (!number) return Nested();
            _i++;
            return Until("))", quoted: true);
        }
        if (c == '{')
        {
            _i++;
            // 设备上的 mksh 里 ${ 命令;} 和 ${|命令;} 也是执行命令
            if (Peek() is ' ' or '\t' or '\n' or '|') return false;
            Unknown(text, ref doubt);
            return Until("}", quoted);
        }
        if (!quoted && c == '"')
        {
            _i++;
            return Quoted(text, ref doubt);
        }
        if (!quoted && c == '\'')
        {
            // $'…' 里带转义时，认不认这种写法的 shell 会在不同的地方收尾，不猜
            int close = _s.IndexOf('\'', ++_i);
            if (close < 0 || _s.IndexOf('\\', _i, close - _i) >= 0) return false;
            Unknown(text, ref doubt);
            _i = close + 1;
            return true;
        }
        if (char.IsAsciiLetter(c) || c == '_')
        {
            Unknown(text, ref doubt);
            while (char.IsAsciiLetterOrDigit(Peek()) || Peek() == '_') _i++;
        }
        else if (char.IsAsciiDigit(c) || c is '@' or '*' or '#' or '?' or '$' or '!' or '-')
        {
            Unknown(text, ref doubt);
            _i++;
        }
        else text.Append('$');
        return true;
    }

    /// <summary>${…} 或 $((…)) 的内容，读到配对的结尾；里面的命令替换照样拆出来。</summary>
    /// <param name="quoted">外面是不是双引号。双引号里的单引号不保护里面的命令替换，各操作符又不一样，见到就不猜了。</param>
    bool Until(string close, bool quoted)
    {
        int parens = 0;
        var ignored = Doubt.None;
        var text = new StringBuilder();   // 内容用不着，只为把里面的命令找出来
        while (!End)
        {
            if (parens == 0 && string.CompareOrdinal(_s, _i, close, 0, close.Length) == 0) { _i += close.Length; return true; }
            char c = _s[_i++];
            switch (c)
            {
                case '\\': if (!End) text.Append(_s[_i++]); break;
                case '\'' when quoted: return false;
                case ';' or '\n' when close == "))": return false;   // 不是算式
                case '\'':
                    int end = _s.IndexOf('\'', _i);
                    if (end < 0) return false;
                    text.Append(_s, _i, end - _i);
                    _i = end + 1;
                    break;
                case '"': if (!Quoted(text, ref ignored)) return false; break;
                case '$': if (!Dollar(text, ref ignored, quoted)) return false; break;
                case '`': if (!Backtick(text, ref ignored, quoted)) return false; break;
                default:
                    if (close == "))") parens += c == '(' ? 1 : c == ')' ? -1 : 0;
                    if (parens < 0) return false;
                    text.Append(c);
                    break;
            }
        }
        return false;
    }

    bool Backtick(StringBuilder text, ref Doubt doubt, bool quoted)
    {
        var inner = new StringBuilder();
        while (true)
        {
            if (End) return false;
            char c = _s[_i++];
            if (c == '`') break;
            if (c == '\\' && quoted && Peek() == '"') return false;   // 双引号里的 \" 要不要先还原，各 shell 不一样
            if (c == '\\' && Peek() is '`' or '\\' or '$') c = _s[_i++];
            inner.Append(c);
        }
        Unknown(text, ref doubt);
        return new ShellSyntax(inner.ToString(), _all, _depth + 1) { _nest = _nest }.Commands(nested: false);
    }
}
