# Strata

The query layer over what Cistern indexed: a small, safe query language, structured filters, sorting and pagination.

Strata is deliberately domain-blind. It knows collections, queries, filters and pages, and nothing about what documents mean or how results are shown. Facets and highlighting live in Compass.

## Install

```bash
dotnet add package abderrelmsd.Strata
```

## Quick start

```csharp
services.AddCistern(/* ... */); services.AddStrata();

var page = await strata.SearchAsync(tenantId, "products", "\"running shoes\" -sandals title:red*",
    filters: [SearchFilter.Eq("status", "open"), SearchFilter.Lt("price", 100)],
    pagination: new Pagination(Page: 2, PageSize: 20),
    sort: [new SortSpec("price")]);          // default: relevance, or newest first when there is no text query
// page.Total, page.Hits (Id, Score, Source), page.HasNext
```

## The query language

| Query | Meaning |
|---|---|
| `red shoes` | Both words (implicit AND) |
| `red OR blue` | Either word |
| `NOT x` or `-x` | Exclude |
| `(a OR b) c` | Grouping |
| `"exact phrase"` | A phrase |
| `field:term` | Restrict to a text field; also `field:"a phrase"` |
| `lam*` | Prefix |

`AND`, `OR` and `NOT` are keywords only in uppercase; lowercase `and` and `or` are ordinary words. A hand-written parser turns the text into Cistern's store-neutral query tree, so Strata never builds SQL, and the store binds every value as a parameter. Hostile input is only ever text.

Queries are bounded: at most 1000 characters, 50 terms and nesting depth 10, with a page size of at most 100. A syntax problem throws `QuerySyntaxException` carrying the character position, so a UI can point at the mistake.

## Filters

Exact and range conditions are **structured filters, not part of the query text**: `Eq`, `Ne`, `In`, `Gt`, `Gte`, `Lt`, `Lte` and `Exists`, on keyword, number, date and boolean fields. Combining text and filters is an AND. Keeping filters out of the language means nobody builds filter strings out of user input.

## Sorting and pages

Results order by the requested sort and then by document id, so pages never overlap or skip. `SearchPage` carries the total, page numbers and `HasNext`.

## The tenant is an argument

Every call names the tenant and passes it to the backend, which filters on it (and, on Postgres, sets the RLS context). Strata does not read any ambient tenant, so cross-tenant tools such as Lens can use it. Tenant-scoped consumers such as Compass resolve the tenant from Bedrock themselves and refuse anything else. Do not expose Strata directly to tenant users.

## Swapping the store

Strata depends only on `ISearchBackend` and `ICollectionRegistry` from Cistern. Replacing Postgres with Elasticsearch or OpenSearch changes neither this API nor the language.

## Depends on

Cistern.
