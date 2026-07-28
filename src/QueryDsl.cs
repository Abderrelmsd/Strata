using System.Text;
using Cistern;

namespace Strata;

public sealed class QuerySyntaxException(string message, int position) : Exception($"{message} (at position {position})")
{
    public int Position { get; } = position;
}

/// <summary>
/// The search query language:
/// <code>
/// red shoes                  both words (implicit AND)
/// red OR blue                either (OR / AND / NOT are uppercase keywords)
/// "running shoes"            exact phrase
/// shoes NOT sandals          exclude    (also: shoes -sandals)
/// (red OR blue) shoes        grouping
/// title:lamp                 restrict to a field;  title:"floor lamp"
/// lam*                       prefix
/// </code>
/// It is parsed into Cistern's backend-neutral query tree, so the same query runs on any backing store.
/// </summary>
public static class QueryDsl
{
    public const int MaxLength = 1000;
    public const int MaxTerms = 50;
    public const int MaxDepth = 10;

    /// <summary>An empty query parses to <see cref="MatchAllNode"/>.</summary>
    public static QueryNode Parse(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return new MatchAllNode();
        if (query.Length > MaxLength) throw new QuerySyntaxException($"The query is longer than {MaxLength} characters", MaxLength);
        var p = new Parser(query);
        var node = p.ParseOr(0);
        p.SkipSpaces();
        if (!p.AtEnd) throw new QuerySyntaxException(p.Peek() == ')' ? "Unmatched ')'" : $"Unexpected '{p.Peek()}'", p.Position);
        return node;
    }

    /// <summary>The positive (non-negated) terms of a query — what a UI should highlight.</summary>
    public static IReadOnlyList<string> PositiveTerms(QueryNode node)
    {
        var terms = new List<string>();
        Collect(node, terms, negated: false);
        return terms;
    }

    private static void Collect(QueryNode n, List<string> terms, bool negated)
    {
        switch (n)
        {
            case TermNode t when !negated: terms.Add(t.Prefix ? t.Text + "*" : t.Text); break;
            case PhraseNode p when !negated: terms.Add('"' + p.Text + '"'); break;
            case AndNode a: foreach (var c in a.Children) Collect(c, terms, negated); break;
            case OrNode o: foreach (var c in o.Children) Collect(c, terms, negated); break;
            case NotNode nn: Collect(nn.Child, terms, !negated); break;
        }
    }

    private sealed class Parser(string s)
    {
        private int _pos; private int _terms;
        public int Position => _pos;
        public bool AtEnd => _pos >= s.Length;
        public char Peek() => _pos < s.Length ? s[_pos] : '\0';

        public void SkipSpaces() { while (_pos < s.Length && char.IsWhiteSpace(s[_pos])) _pos++; }

        public QueryNode ParseOr(int depth)
        {
            if (depth > MaxDepth) throw new QuerySyntaxException("The query is nested too deeply", _pos);
            var parts = new List<QueryNode> { ParseAnd(depth) };
            while (TakeKeyword("OR")) parts.Add(ParseAnd(depth));
            return parts.Count == 1 ? parts[0] : new OrNode(parts);
        }

        private QueryNode ParseAnd(int depth)
        {
            var parts = new List<QueryNode> { ParseUnary(depth) };
            while (true)
            {
                SkipSpaces();
                if (AtEnd || Peek() == ')' || AtKeyword("OR")) break;
                TakeKeyword("AND");
                parts.Add(ParseUnary(depth));
            }
            return parts.Count == 1 ? parts[0] : new AndNode(parts);
        }

        private QueryNode ParseUnary(int depth)
        {
            SkipSpaces();
            if (AtEnd) throw new QuerySyntaxException("The query ends unexpectedly", _pos);
            if (TakeKeyword("NOT")) return new NotNode(ParseUnary(depth));
            if (Peek() == '-' && _pos + 1 < s.Length && !char.IsWhiteSpace(s[_pos + 1])) { _pos++; return new NotNode(ParseUnary(depth)); }
            return ParsePrimary(depth);
        }

        private QueryNode ParsePrimary(int depth)
        {
            SkipSpaces();
            if (Peek() == '(')
            {
                _pos++;
                var inner = ParseOr(depth + 1);
                SkipSpaces();
                if (AtEnd || Peek() != ')') throw new QuerySyntaxException("Missing ')'", _pos);
                _pos++;
                return inner;
            }
            if (Peek() == ')') throw new QuerySyntaxException("Unexpected ')'", _pos);

            string? field = null;
            var word = ReadWord();
            if (!AtEnd && Peek() == ':' && IsFieldName(word))
            {
                field = word; _pos++;
                if (AtEnd || char.IsWhiteSpace(Peek())) throw new QuerySyntaxException($"'{field}:' needs a term after it", _pos);
                word = null;
            }

            if (++_terms > MaxTerms) throw new QuerySyntaxException($"The query has more than {MaxTerms} terms", _pos);
            if (Peek() == '"') return new PhraseNode(ReadPhrase(), field);

            var text = word ?? ReadWord();
            if (text.Length == 0) throw new QuerySyntaxException(AtEnd ? "The query ends unexpectedly" : $"Unexpected '{Peek()}'", _pos);
            var prefix = text.EndsWith('*');
            if (prefix) text = text.TrimEnd('*');
            if (text.Length == 0) throw new QuerySyntaxException("A prefix needs at least one character before '*'", _pos);
            return new TermNode(text, field, prefix);
        }

        private string ReadWord()
        {
            var start = _pos;
            while (_pos < s.Length && !char.IsWhiteSpace(s[_pos]) && s[_pos] is not ('(' or ')' or '"' or ':')) _pos++;
            return s[start.._pos];
        }

        private string ReadPhrase()
        {
            var open = _pos; _pos++;
            var sb = new StringBuilder();
            while (_pos < s.Length && s[_pos] != '"') sb.Append(s[_pos++]);
            if (AtEnd) throw new QuerySyntaxException("Unterminated phrase (missing closing quote)", open);
            _pos++;
            if (sb.ToString().Trim().Length == 0) throw new QuerySyntaxException("An empty phrase", open);
            return sb.ToString();
        }

        private bool AtKeyword(string kw)
        {
            SkipSpaces();
            return string.CompareOrdinal(s, _pos, kw, 0, kw.Length) == 0 && (_pos + kw.Length == s.Length || char.IsWhiteSpace(s[_pos + kw.Length]) || s[_pos + kw.Length] is '(' or '"');
        }

        private bool TakeKeyword(string kw)
        {
            if (!AtKeyword(kw)) return false;
            _pos += kw.Length;
            return true;
        }

        private static bool IsFieldName(string w) => w.Length > 0 && (char.IsLetter(w[0]) || w[0] == '_') && w.All(c => char.IsLetterOrDigit(c) || c == '_');
    }
}
