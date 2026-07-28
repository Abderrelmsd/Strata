using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Cistern;

namespace Strata.Tests;

public class DslTests
{
    private static QueryNode P(string q) => QueryDsl.Parse(q);
    private static TermNode T(string t, string? f = null, bool prefix = false) => new(t, f, prefix);

    [Fact]
    public void Blank_queries_match_everything()
    {
        Assert.IsType<MatchAllNode>(P(null));
        Assert.IsType<MatchAllNode>(P("   "));
    }

    [Fact]
    public void Words_are_ANDed_implicitly_and_explicitly()
    {
        Assert.Equal(T("red"), P("red"));
        Assert.Equal(new AndNode([T("red"), T("shoes")]), P("red shoes"), NodeComparer.Instance);
        Assert.Equal(new AndNode([T("red"), T("shoes")]), P("red AND shoes"), NodeComparer.Instance);
    }

    [Fact]
    public void OR_binds_looser_than_AND_and_parentheses_group()
    {
        Assert.Equal(new OrNode([T("a"), new AndNode([T("b"), T("c")])]), P("a OR b c"), NodeComparer.Instance);
        Assert.Equal(new AndNode([new OrNode([T("a"), T("b")]), T("c")]), P("(a OR b) c"), NodeComparer.Instance);
        Assert.Equal(new OrNode([T("a"), T("b"), T("c")]), P("a OR b OR c"), NodeComparer.Instance);
    }

    [Fact]
    public void NOT_dash_phrases_prefixes_and_fields()
    {
        Assert.Equal(new AndNode([T("shoes"), new NotNode(T("sandals"))]), P("shoes NOT sandals"), NodeComparer.Instance);
        Assert.Equal(new AndNode([T("shoes"), new NotNode(T("sandals"))]), P("shoes -sandals"), NodeComparer.Instance);
        Assert.Equal(new NotNode(new OrNode([T("a"), T("b")])), P("NOT (a OR b)"), NodeComparer.Instance);
        Assert.Equal(new PhraseNode("running shoes"), P("\"running shoes\""), NodeComparer.Instance);
        Assert.Equal(T("lam", null, true), P("lam*"), NodeComparer.Instance);
        Assert.Equal(T("lamp", "title"), P("title:lamp"), NodeComparer.Instance);
        Assert.Equal(new PhraseNode("floor lamp", "title"), P("title:\"floor lamp\""), NodeComparer.Instance);
        Assert.Equal(T("la", "title", true), P("title:la*"), NodeComparer.Instance);
        Assert.Equal(new AndNode([T("well-known"), T("a.b")]), P("well-known a.b"), NodeComparer.Instance);
    }

    [Fact]
    public void Lowercase_keywords_and_stray_colons_are_ordinary_words()
    {
        Assert.Equal(new AndNode([T("this"), T("and"), T("that"), T("or"), T("not")]), P("this and that or not"), NodeComparer.Instance);
        Assert.Equal(new AndNode([T("ratio"), T("1"), T("2")]), P("ratio 1 2"), NodeComparer.Instance);
        Assert.Equal(new PhraseNode("a:b"), P("\"a:b\""), NodeComparer.Instance);
        Assert.Equal(new NotNode(T("x")), P("NOT x"), NodeComparer.Instance);
        Assert.Equal(T("-"), P("- "), NodeComparer.Instance);                              // a lone dash is a word, not a negation
    }

    [Theory]
    [InlineData("(a OR b", "Missing ')'")]
    [InlineData("a OR b)", "Unmatched ')'")]
    [InlineData("\"unterminated", "Unterminated phrase")]
    [InlineData("a OR", "ends unexpectedly")]
    [InlineData("NOT", "ends unexpectedly")]
    [InlineData("title:", "needs a term")]
    [InlineData("*", "prefix needs at least one character")]
    [InlineData("\"  \"", "empty phrase")]
    [InlineData("()", "Unexpected ')'")]
    public void Malformed_queries_report_what_is_wrong_and_where(string query, string expected)
    {
        var ex = Assert.Throws<QuerySyntaxException>(() => P(query));
        Assert.Contains(expected, ex.Message);
        Assert.True(ex.Position >= 0);
    }

    [Fact]
    public void Limits_protect_the_backend()
    {
        Assert.Throws<QuerySyntaxException>(() => P(new string('a', QueryDsl.MaxLength + 1)));
        Assert.Throws<QuerySyntaxException>(() => P(string.Join(' ', Enumerable.Range(0, QueryDsl.MaxTerms + 1).Select(i => "w" + i))));
        Assert.Throws<QuerySyntaxException>(() => P(new string('(', 30) + "a" + new string(')', 30)));
        Assert.NotNull(P(string.Join(' ', Enumerable.Range(0, QueryDsl.MaxTerms).Select(i => "w" + i))));
    }

    [Fact]
    public void Injection_attempts_are_just_text()
    {
        var node = P("'; DROP TABLE cistern_documents; --");
        Assert.All(QueryDsl.PositiveTerms(node), t => Assert.DoesNotContain("\"", t));   // parsed into plain terms; backends only ever bind them as parameters
        Assert.IsType<AndNode>(node);
    }

    [Fact]
    public void Positive_terms_exclude_negated_ones()
    {
        Assert.Equal(["red", "\"running shoes\"", "lam*"], QueryDsl.PositiveTerms(P("red \"running shoes\" -blue lam* NOT (x OR y)")));
    }

    private sealed class NodeComparer : IEqualityComparer<QueryNode>
    {
        public static readonly NodeComparer Instance = new();
        public bool Equals(QueryNode? a, QueryNode? b) => Show(a) == Show(b);
        public int GetHashCode(QueryNode n) => Show(n).GetHashCode();
        private static string Show(QueryNode? n) => n switch
        {
            null => "null",
            MatchAllNode => "*",
            TermNode t => $"T({t.Field}:{t.Text}{(t.Prefix ? "*" : "")})",
            PhraseNode p => $"P({p.Field}:{p.Text})",
            AndNode a => "AND(" + string.Join(",", a.Children.Select(Show)) + ")",
            OrNode o => "OR(" + string.Join(",", o.Children.Select(Show)) + ")",
            NotNode nn => "NOT(" + Show(nn.Child) + ")",
            _ => "?",
        };
    }
}

public class SearchTests
{
    private static readonly CollectionDefinition Products = new("products",
    [
        new FieldDefinition("title", FieldType.Text) { Weight = TextWeight.A },
        new FieldDefinition("body", FieldType.Text) { Weight = TextWeight.C },
        new FieldDefinition("status", FieldType.Keyword),
        new FieldDefinition("price", FieldType.Number),
    ]);

    private static async Task<(ServiceProvider Sp, IStrata Strata)> Seed(int extra = 0)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddCistern(o => o.Collections.Add(Products));
        s.AddStrata();
        var sp = s.BuildServiceProvider();
        var backend = sp.GetRequiredService<ISearchBackend>();
        IndexDocument D(string id, string title, string body, string status, double price) => new(id, new JsonObject { ["title"] = title, ["body"] = body, ["status"] = status, ["price"] = price });
        var ops = new List<IndexOperation>
        {
            IndexOperation.Upsert("acme", "products", D("1", "Red running shoes", "Light and fast", "open", 80)),
            IndexOperation.Upsert("acme", "products", D("2", "Blue running jacket", "Warm winter red trim", "open", 120)),
            IndexOperation.Upsert("acme", "products", D("3", "Green hiking boots", "Sturdy leather", "closed", 150)),
            IndexOperation.Upsert("globex", "products", D("1", "Secret red prototype", "Confidential", "open", 1)),
        };
        for (var i = 0; i < extra; i++) ops.Add(IndexOperation.Upsert("acme", "products", D($"x{i:D3}", $"Filler item {i}", "filler", "open", i)));
        await backend.WriteBatchAsync(ops, sp.GetRequiredService<ICollectionRegistry>().All);
        return (sp, sp.GetRequiredService<IStrata>());
    }

    [Fact]
    public async Task The_dsl_drives_the_backend_and_results_carry_ids_scores_and_sources()
    {
        var (sp, strata) = await Seed();
        await using var _ = sp;

        var r = await strata.SearchAsync("acme", "products", "red running");
        Assert.Equal(["1", "2"], r.Hits.Select(h => h.Id));                                   // doc 2 has "red" in the body only, so it ranks second
        Assert.True(r.Hits[0].Score > r.Hits[1].Score && r.Hits[1].Score > 0);
        Assert.Equal("Red running shoes", (string)r.Hits[0].Source["title"]!);

        Assert.Equal(["1", "2"], (await strata.SearchAsync("acme", "products", "running")).Hits.Select(h => h.Id).Order());
        Assert.Equal(["1", "2"], (await strata.SearchAsync("acme", "products", "red")).Hits.Select(h => h.Id));           // title match outranks body match
        Assert.Equal(["2"], (await strata.SearchAsync("acme", "products", "red -shoes")).Hits.Select(h => h.Id));
        Assert.Equal(["1"], (await strata.SearchAsync("acme", "products", "body:fast")).Hits.Select(h => h.Id));
        Assert.Equal(["3"], (await strata.SearchAsync("acme", "products", "\"hiking boots\" OR zzz")).Hits.Select(h => h.Id));
        Assert.Equal(3, (await strata.SearchAsync("acme", "products", null)).Total);
    }

    [Fact]
    public async Task Filters_sorting_and_pagination_combine()
    {
        var (sp, strata) = await Seed(extra: 45);
        await using var _ = sp;

        var open = await strata.SearchAsync("acme", "products", "running", [SearchFilter.Eq("status", "open"), SearchFilter.Lt("price", 100)]);
        Assert.Equal(["1"], open.Hits.Select(h => h.Id));

        var p1 = await strata.SearchAsync("acme", "products", "filler", pagination: new Pagination(1, 20), sort: [new SortSpec("price")]);
        var p3 = await strata.SearchAsync("acme", "products", "filler", pagination: new Pagination(3, 20), sort: [new SortSpec("price")]);
        Assert.Equal((45, 20, 3, true), (p1.Total, p1.Hits.Count, p1.TotalPages, p1.HasNext));
        Assert.Equal((5, false), (p3.Hits.Count, p3.HasNext));
        Assert.Equal("x000", p1.Hits[0].Id); Assert.Equal("x044", p3.Hits[^1].Id);

        var all = new List<string>();
        for (var page = 1; page <= 3; page++) all.AddRange((await strata.SearchAsync("acme", "products", "filler", pagination: new Pagination(page, 20), sort: [new SortSpec("price", true)])).Hits.Select(h => h.Id));
        Assert.Equal(45, all.Distinct().Count());                                          // pages never overlap or skip
    }

    [Fact]
    public async Task Tenants_only_ever_see_their_own_documents()
    {
        var (sp, strata) = await Seed();
        await using var _ = sp;
        Assert.Equal(["1"], (await strata.SearchAsync("globex", "products", "red")).Hits.Select(h => h.Id));
        Assert.Equal("Secret red prototype", (string)(await strata.GetAsync("globex", "products", "1"))!.Fields["title"]!);
        Assert.Equal(1, await strata.CountAsync("globex", "products"));
        Assert.Null(await strata.GetAsync("initech", "products", "1"));
        Assert.Empty((await strata.SearchAsync("initech", "products", "red")).Hits);
        await Assert.ThrowsAsync<InvalidQueryException>(() => strata.SearchAsync("", "products", "red"));
    }

    [Fact]
    public async Task Bad_input_fails_with_typed_errors()
    {
        var (sp, strata) = await Seed();
        await using var _ = sp;
        await Assert.ThrowsAsync<QuerySyntaxException>(() => strata.SearchAsync("acme", "products", "(red"));
        await Assert.ThrowsAsync<UnknownCollectionException>(() => strata.SearchAsync("acme", "ghosts", "red"));
        await Assert.ThrowsAsync<InvalidQueryException>(() => strata.SearchAsync("acme", "products", "nofield:red"));
        await Assert.ThrowsAsync<InvalidQueryException>(() => strata.SearchAsync("acme", "products", "red", [SearchFilter.Eq("title", "x")]));
        await Assert.ThrowsAsync<InvalidQueryException>(() => strata.SearchAsync("acme", "products", "red", pagination: new Pagination(0, 10)));
        await Assert.ThrowsAsync<InvalidQueryException>(() => strata.SearchAsync("acme", "products", "red", pagination: new Pagination(1, 500)));
        await Assert.ThrowsAsync<UnknownCollectionException>(() => strata.CountAsync("acme", "ghosts"));
    }
}
