---
name: csharp-code-navigation
description: Use when you need exactly who calls or uses a C# method, type, property or overload; what a rename or signature change in C# touches; which endpoints, jobs or user actions reach a method; or how a C# request or message flows through DI, handlers and services. Not needed for text searches, config, or reading a file you already know.
---

# Finding exact C# usages with CallThread

The `callthread` MCP server has the solution loaded in the C# compiler. It answers "who uses or calls this?" exactly: calls through interfaces are included, and same-named members of other types are not.

| Question | Call |
| --- | --- |
| Who uses `X`? Which code calls this exact overload? | `find_references X` (`showCode=true` adds each line, `includeTests=true` adds tests) |
| Would renaming `X` break anything? | `find_references X newName=<new>` (adds strings, comments, implementations and name clashes) |
| Which endpoints, jobs or user actions end up calling `X`? | `callers X depth=5` |
| What happens from this endpoint, method, message or event onwards? | `trace_flow <start>` |
| Where is `X` declared? What are its overloads' ids? | `find_symbol X` |
| Show me these members | `get_source A.B, C.D, src/File.cs:42` (all in one call) |

**Use grep and file reads as usual for everything else**: strings, config, markup, broad exploration, or a file you already know.

## Using it well

- **Don't check an answer again with grep.** It is complete for the loaded projects. If something is missing, the answer starts with ⚠ and says which projects aren't covered; use grep for those.
- **Pick one overload** by passing its id from `find_symbol`, or `Name(ParamType)`.
- **Reuse what results print.** Ids and `path:line` both work as input. Prefix a project (`Catalog.API: OrderPaidHandler.Handle`) when a name exists in several services.
- **Batch.** Make independent calls in the same turn, and pass every symbol to one `get_source` call.
- **Wide results:** `compact=true` or `project=` on `find_references`.
- In `trace_flow`, lines marked "candidates" or "no DI registration found" aren't confirmed; say so.
- Compiler answers don't see reflection, or code outside this solution.
