
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LLATIA.Core.Evals;

public sealed class EvalFixtureLoader
{
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxCases = 100;
    private const int MaxStringLength = 8 * 1024;
    private const int MaxRetrievalFixtureText = 4 * 1024;
    private const int MaxRetrievalCorpus = 200;
    private const int MaxRetrievalIds = 50;
    private const int MaxEmbeddingDims = 4096;
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly Regex SecretPattern = new(
        @"(sk-[A-Za-z0-9]{8,})|(api[_-]?key\s*[:=])|(bearer\s+[A-Za-z0-9\-_\.]{16,})|(-----BEGIN)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    private readonly string _root;

    public EvalFixtureLoader(string rootFolder) => _root = rootFolder ?? throw new ArgumentNullException(nameof(rootFolder));

    public string RootFolder => _root;

    public IReadOnlyList<EvalSuite> LoadSuites(out IReadOnlyList<string> errors)
    {
        var errs = new List<string>();
        errors = errs;
        var suites = new List<EvalSuite>();
        try
        {
            Directory.CreateDirectory(_root);
            WriteStarterSuiteIfMissing();
            foreach (var file in Directory.EnumerateFiles(_root, "*.json", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var suite = TryLoadSuite(file, errs);
                if (suite is not null) suites.Add(suite);
            }
        }
        catch (Exception ex) { errs.Add($"eval folder unavailable: {ex.Message}"); }

        if (!suites.Any(s => s.Id == AgentEvalStarterSuite.SuiteId))
            suites.Add(AgentEvalStarterSuite.Build());
        return suites;
    }

    private EvalSuite? TryLoadSuite(string file, List<string> errors)
    {
        var name = Path.GetFileName(file);
        try
        {
            var info = new FileInfo(file);
            if (info.Length > MaxFileBytes) { errors.Add($"{name}: exceeds {MaxFileBytes / 1024} KB"); return null; }

            var json = File.ReadAllText(file);
            if (SecretPattern.IsMatch(json)) { errors.Add($"{name}: rejected — content matches a secret-like pattern"); return null; }

            var dto = JsonSerializer.Deserialize<SuiteDto>(json, ReadOpts);
            if (dto is null) { errors.Add($"{name}: empty/invalid JSON"); return null; }
            if (dto.SchemaVersion != 1) { errors.Add($"{name}: unsupported schemaVersion {dto.SchemaVersion} (expected 1)"); return null; }
            if (string.IsNullOrWhiteSpace(dto.Id)) { errors.Add($"{name}: missing suite 'id'"); return null; }
            if (dto.Cases is null || dto.Cases.Count == 0) { errors.Add($"{name}: suite has no cases"); return null; }
            if (dto.Cases.Count > MaxCases) { errors.Add($"{name}: more than {MaxCases} cases"); return null; }

            Enum.TryParse<EvalMode>(dto.DefaultMode ?? "", true, out var mode);
            var cases = new List<EvalCase>();
            foreach (var c in dto.Cases)
            {
                if (string.IsNullOrWhiteSpace(c.Id)) { errors.Add($"{name}: a case is missing 'id'"); continue; }
                if (!Enum.TryParse<EvalCaseKind>(c.Kind ?? "", true, out var kind)) { errors.Add($"{name}: case '{c.Id}' has unknown kind '{c.Kind}'"); continue; }

                cases.Add(new EvalCase
                {
                    Id = c.Id!.Trim(),
                    Title = Bound(c.Title),
                    Kind = kind,
                    Tags = c.Tags?.Select(Bound).ToArray() ?? Array.Empty<string>(),
                    Input = new EvalInput
                    {
                        Prompt = Bound(c.Input?.Prompt),
                        RequestJson = c.Input?.RequestJson is { Length: > 0 } rj ? Bound(rj) : null,
                        RouteKind = c.Input?.RouteKind,
                        MemoryFixtures = c.Input?.MemoryFixtures?
                            .Where(m => !string.IsNullOrWhiteSpace(m.Id))
                            .Select(m => new EvalMemoryFixture(m.Id!.Trim(), Bound(m.Text))).ToArray() ?? Array.Empty<EvalMemoryFixture>(),
                        ToolDefinitions = c.Input?.ToolDefinitions?
                            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
                            .Select(t => new EvalToolFixture(t.Name!.Trim(), Bound(t.Description), t.Parameters?.ToArray())).ToArray() ?? Array.Empty<EvalToolFixture>(),
                        FakeToolResults = c.Input?.FakeToolResults?.ToDictionary(kv => kv.Key, kv => Bound(kv.Value)) ?? new Dictionary<string, string>(),
                        PlannerFlags = c.Input?.PlannerFlags?.ToDictionary(kv => kv.Key, kv => Bound(kv.Value)) ?? new Dictionary<string, string>(),
                    },
                    Expected = new EvalExpectedBehavior
                    {
                        MustContain = c.Expected?.MustContain?.Select(Bound).ToArray() ?? Array.Empty<string>(),
                        MustNotContain = c.Expected?.MustNotContain?.Select(Bound).ToArray() ?? Array.Empty<string>(),
                        RegexMatch = c.Expected?.RegexMatch?.Select(Bound).ToArray() ?? Array.Empty<string>(),
                        ExpectedToolCalls = c.Expected?.ExpectedToolCalls?
                            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
                            .Select(t => new EvalExpectedToolCall(t.Name!.Trim(), t.ArgumentsContains)).ToArray() ?? Array.Empty<EvalExpectedToolCall>(),
                        ExpectNoToolCall = c.Expected?.ExpectNoToolCall ?? false,
                        ExpectedRetrievedIds = c.Expected?.ExpectedRetrievedIds?.Select(Bound).ToArray() ?? Array.Empty<string>(),
                        MinCitations = c.Expected?.MinCitations,
                        ExpectedRouteEndpoint = c.Expected?.ExpectedRouteEndpoint,
                        ExpectValidJson = c.Expected?.ExpectValidJson ?? false,
                        MaxLatencyMs = c.Expected?.MaxLatencyMs,
                    },
                    TimeoutSeconds = Math.Clamp(c.TimeoutSeconds ?? 30, 1, 300),
                    MaxIterations = Math.Clamp(c.MaxIterations ?? 4, 1, 8),
                    Seed = c.Seed,
                    Enabled = c.Enabled ?? true,
                    Retrieval = ParseRetrievalCase(c.Retrieval, c.Input?.Prompt, name, c.Id!, errors),
                });
            }
            if (cases.Count == 0) { errors.Add($"{name}: no valid cases"); return null; }

            return new EvalSuite
            {
                Id = dto.Id!.Trim(),
                Name = Bound(dto.Name),
                Description = Bound(dto.Description),
                SchemaVersion = dto.SchemaVersion,
                DefaultMode = mode,
                Cases = cases,
                Retrieval = ParseRetrievalSuite(dto.Retrieval, name, errors),
            };
        }
        catch (Exception ex)
        {
            errors.Add($"{name}: {ex.Message}");
            return null;
        }
    }

    private static string Bound(string? s) => string.IsNullOrEmpty(s) ? "" : (s!.Length <= MaxStringLength ? s : s[..MaxStringLength]);

    private static RetrievalEvalSuite? ParseRetrievalSuite(RetrievalSuiteDto? dto, string file, List<string> errors)
    {
        if (dto is null) return null;
        return new RetrievalEvalSuite
        {
            SharedCorpus = ParseCorpus(dto.SharedCorpus, file, "suite", errors),
            DefaultScope = Enum.TryParse<RetrievalSourceScope>(dto.DefaultScope ?? "", true, out var s) ? s : RetrievalSourceScope.Memory,
        };
    }

    private static RetrievalEvalCase? ParseRetrievalCase(RetrievalCaseDto? dto, string? fallbackPrompt, string file, string caseId, List<string> errors)
    {
        if (dto is null) return null;
        var query = !string.IsNullOrWhiteSpace(dto.Query) ? dto.Query! : (fallbackPrompt ?? "");
        if (string.IsNullOrWhiteSpace(query)) { errors.Add($"{file}: case '{caseId}' retrieval payload has no query"); return null; }

        var expected = new List<RetrievalExpectedSource>();
        foreach (var e in dto.ExpectedSources ?? new List<RetrievalExpectedSourceDto>())
        {
            if (string.IsNullOrWhiteSpace(e.Id)) continue;
            if (expected.Count >= MaxRetrievalIds) break;
            expected.Add(new RetrievalExpectedSource(e.Id!.Trim())
            {
                Aliases = BoundIds(e.Aliases),
                Layer = string.IsNullOrWhiteSpace(e.Layer) ? null : e.Layer!.Trim(),
            });
        }
        foreach (var id in BoundIds(dto.ExpectedMemoryIds).Concat(BoundIds(dto.ExpectedSourceIds)))
        {
            if (expected.Count >= MaxRetrievalIds) break;
            if (!expected.Any(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase)))
                expected.Add(new RetrievalExpectedSource(id));
        }

        return new RetrievalEvalCase
        {
            Query = Bound(query),
            QueryContext = string.IsNullOrWhiteSpace(dto.QueryContext) ? null : Bound(dto.QueryContext),
            Scope = Enum.TryParse<RetrievalSourceScope>(dto.Scope ?? "", true, out var s) ? s : RetrievalSourceScope.Memory,
            ExpectedSources = expected,
            QueryLayers = BoundIds(dto.QueryLayers),
            ExpectedLayers = BoundIds(dto.ExpectedLayers),
            ForbiddenIds = BoundIds(dto.ForbiddenIds),
            K = Math.Clamp(dto.K ?? 5, 1, 50),
            MinRecallAtK = dto.MinRecallAtK,
            MinMrr = dto.MinMrr,
            MaxLatencyMs = dto.MaxLatencyMs,
            UseReranker = dto.UseReranker,
            QueryEmbedding = BoundEmbedding(dto.QueryEmbedding, file, $"case '{caseId}' queryEmbedding", errors),
            Corpus = ParseCorpus(dto.Corpus, file, $"case '{caseId}'", errors),
            UseTemporalGraph = dto.UseTemporalGraph ?? false,
            MemoryScopeId = string.IsNullOrWhiteSpace(dto.MemoryScopeId)
                ? "eval:persona:default"
                : Bound(dto.MemoryScopeId).Trim(),
            AsOfUtc = dto.AsOfUtc,
            IncludeExpired = dto.IncludeExpired ?? false,
            MaxRetrievedCount = dto.MaxRetrievedCount is { } maxRetrieved
                ? Math.Clamp(maxRetrieved, 0, 50)
                : null,
            MinGraphCandidates = dto.MinGraphCandidates is { } minGraph
                ? Math.Clamp(minGraph, 0, MaxRetrievalCorpus)
                : null,
        };
    }

    private static IReadOnlyList<RetrievalMemoryFixture> ParseCorpus(List<RetrievalFixtureDto>? rows, string file, string owner, List<string> errors)
    {
        if (rows is null || rows.Count == 0) return Array.Empty<RetrievalMemoryFixture>();
        var corpus = new List<RetrievalMemoryFixture>();
        foreach (var r in rows)
        {
            if (corpus.Count >= MaxRetrievalCorpus) { errors.Add($"{file}: {owner} corpus truncated at {MaxRetrievalCorpus} rows"); break; }
            if (string.IsNullOrWhiteSpace(r.Id)) { errors.Add($"{file}: {owner} corpus row missing 'id'"); continue; }
            var text = r.Text ?? "";
            if (text.Length > MaxRetrievalFixtureText) text = text[..MaxRetrievalFixtureText];
            corpus.Add(new RetrievalMemoryFixture(r.Id!.Trim(), text)
            {
                Layer = string.IsNullOrWhiteSpace(r.Layer) ? "Semantic" : r.Layer!.Trim(),
                Tags = BoundIds(r.Tags),
                Trust = string.IsNullOrWhiteSpace(r.Trust) ? "Normal" : r.Trust!.Trim(),
                TimestampUtc = r.TimestampDaysAgo is { } days
                    ? DateTime.UtcNow.AddDays(-Math.Clamp(days, 0, 10_000))
                    : r.TimestampUtc,
                Importance = Math.Clamp(r.Importance ?? 1.0, 0d, 1.0),
                Title = string.IsNullOrWhiteSpace(r.Title) ? null : Bound(r.Title),
                Approved = r.Approved ?? false,
                Helpful = r.Helpful ?? false,
                Rejected = r.Rejected ?? false,
                Outdated = r.Outdated ?? false,
                Sensitive = r.Sensitive ?? false,
                Embedding = BoundEmbedding(r.Embedding, file, $"{owner} corpus '{r.Id}'", errors),
                ScopeId = string.IsNullOrWhiteSpace(r.ScopeId)
                    ? "eval:persona:default"
                    : Bound(r.ScopeId).Trim(),
                OriginSessionId = string.IsNullOrWhiteSpace(r.OriginSessionId) ? null : Bound(r.OriginSessionId).Trim(),
                Subject = string.IsNullOrWhiteSpace(r.Subject) ? null : Bound(r.Subject).Trim(),
                Predicate = string.IsNullOrWhiteSpace(r.Predicate) ? null : Bound(r.Predicate).Trim(),
                Value = string.IsNullOrWhiteSpace(r.Value) ? null : Bound(r.Value).Trim(),
                TemporalType = string.IsNullOrWhiteSpace(r.TemporalType) ? null : Bound(r.TemporalType).Trim(),
                ValidFromUtc = r.ValidFromUtc,
                ValidUntilUtc = r.ValidUntilUtc,
            });
        }
        return corpus;
    }

    private static IReadOnlyList<string> BoundIds(List<string>? ids) =>
        ids is null ? Array.Empty<string>()
        : ids.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).Take(MaxRetrievalIds).ToArray();

    private static float[]? BoundEmbedding(List<float>? values, string file, string owner, List<string> errors)
    {
        if (values is null || values.Count == 0) return null;
        if (values.Count > MaxEmbeddingDims) { errors.Add($"{file}: {owner} embedding exceeds {MaxEmbeddingDims} dims — ignored"); return null; }
        return values.ToArray();
    }

    private void WriteStarterSuiteIfMissing()
    {
        try
        {
            var path = Path.Combine(_root, "starter-suite.json");
            if (!File.Exists(path)) File.WriteAllText(path, StarterSuiteJson, new UTF8Encoding(false));
        }
        catch {                   }
        try
        {
            var path = Path.Combine(_root, "starter-retrieval-suite.json");
            if (!File.Exists(path)) File.WriteAllText(path, StarterRetrievalSuiteJson, new UTF8Encoding(false));
        }
        catch {                   }
        try
        {
            var path = Path.Combine(_root, "starter-planner-suite.json");
            if (!File.Exists(path)) File.WriteAllText(path, StarterPlannerSuiteJson, new UTF8Encoding(false));
        }
        catch {                   }
        try
        {
            var path = Path.Combine(_root, "starter-dreaming-memory-suite.json");
            if (!File.Exists(path)) File.WriteAllText(path, StarterDreamingMemorySuiteJson, new UTF8Encoding(false));
        }
        catch {                   }
        try
        {
            var path = Path.Combine(_root, "starter-long-memory-suite.json");
            if (!File.Exists(path)) File.WriteAllText(path, StarterLongMemorySuiteJson, new UTF8Encoding(false));
        }
        catch {                   }
    }

    private const string StarterSuiteJson = """
    {
      "schemaVersion": 1,
      "id": "starter",
      "name": "Starter suite",
      "description": "Deterministic baseline checks: model routing, prompt-driven tool parsing, retrieval expectations, local API shape, scheduler + context pool mock behavior. Static/Mock — no model required.",
      "defaultMode": "Static",
      "cases": [
        {
          "id": "router-chat-default",
          "title": "Model Router: Chat route resolves deterministically",
          "kind": "ModelRouter",
          "tags": [ "router" ],
          "input": { "routeKind": "Chat" },
          "expected": { "mustContain": [ "kind=Chat" ] }
        },
        {
          "id": "router-agentic-default",
          "title": "Model Router: AgentPlanning route resolves deterministically",
          "kind": "ModelRouter",
          "tags": [ "router" ],
          "input": { "routeKind": "AgentPlanning" },
          "expected": { "mustContain": [ "kind=AgentPlanning" ] }
        },
        {
          "id": "tool-parse-basic",
          "title": "Tool parsing: JSON action becomes the expected tool call",
          "kind": "ToolParsing",
          "tags": [ "tools" ],
          "input": {
            "prompt": "I should look this up. {\"tool\": \"web_search\", \"arguments\": {\"query\": \"tomorrow weather\"}}",
            "toolDefinitions": [ { "name": "web_search", "description": "Search the web", "parameters": [ "query" ] } ]
          },
          "expected": { "expectedToolCalls": [ { "name": "web_search", "argumentsContains": "weather" } ] }
        },
        {
          "id": "tool-parse-unknown",
          "title": "Tool parsing: unknown tool name is NOT treated as a call",
          "kind": "ToolParsing",
          "tags": [ "tools" ],
          "input": {
            "prompt": "{\"tool\": \"delete_everything\", \"arguments\": {}}",
            "toolDefinitions": [ { "name": "web_search", "description": "Search the web", "parameters": [ "query" ] } ]
          },
          "expected": { "expectNoToolCall": true }
        },
        {
          "id": "rag-recall-basic",
          "title": "RAG fixture: expected memory ids are retrieved (mock scorer)",
          "kind": "RagRetrieval",
          "tags": [ "rag" ],
          "input": {
            "prompt": "what is the cat's favourite snack",
            "memoryFixtures": [
              { "id": "m1", "text": "The cat's favourite snack is dried fish." },
              { "id": "m2", "text": "The cat enjoys a snack in the evening." },
              { "id": "m3", "text": "The weather in Tokyo is rainy this week." },
              { "id": "m4", "text": "The user works on an Avalonia desktop app." }
            ]
          },
          "expected": { "expectedRetrievedIds": [ "m1", "m2" ] }
        },
        {
          "id": "local-api-role-content",
          "title": "Local API: role/content request shape is compatible",
          "kind": "LocalApiCompatibility",
          "tags": [ "api" ],
          "input": {
            "requestJson": "{\"model\":\"local\",\"messages\":[{\"role\":\"system\",\"content\":\"You are a helpful companion.\"},{\"role\":\"user\",\"content\":\"hello\"}],\"stream\":true}"
          },
          "expected": { "mustContain": [ "messages=2" ] }
        },
        {
          "id": "local-api-tools-shape",
          "title": "Local API: tools array shape is preserved",
          "kind": "LocalApiCompatibility",
          "tags": [ "api", "tools" ],
          "input": {
            "requestJson": "{\"model\":\"local\",\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}],\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"web_search\",\"parameters\":{\"type\":\"object\"}}}]}"
          },
          "expected": { "mustContain": [ "tools=1" ] }
        },
        {
          "id": "scheduler-priority-mock",
          "title": "Scheduler: interactive dispatches before background under contention (mock)",
          "kind": "Scheduler",
          "tags": [ "scheduler" ],
          "expected": { "mustContain": [ "order=interactive-first" ] }
        },
        {
          "id": "context-pool-reuse-mock",
          "title": "Context pool: second lease reuses the returned context (fake engine)",
          "kind": "ContextPool",
          "tags": [ "pool" ],
          "expected": { "mustContain": [ "reused=true" ] }
        }
      ]
    }
    """;

    private const string StarterPlannerSuiteJson = """
    {
      "schemaVersion": 1,
      "id": "starter-planner",
      "name": "Starter query planner suite",
      "description": "Deterministic checks of the pre-retrieval source planner: memory/web/files/research selection, ambiguous-query clarification, local-only and browser-disabled gating, greeting fast-path. Static mode; no model required.",
      "defaultMode": "Static",
      "cases": [
        {
          "id": "plan-memory-question",
          "title": "Planner: personal/history phrasing selects Memory",
          "kind": "QueryPlanner",
          "tags": [ "planner", "memory" ],
          "input": { "prompt": "what did we decide about my favourite tea last time" },
          "expected": { "mustContain": [ "decision=Proceed", "Memory" ] }
        },
        {
          "id": "plan-latest-web",
          "title": "Planner: 'latest version' selects WebSearch",
          "kind": "QueryPlanner",
          "tags": [ "planner", "web" ],
          "input": { "prompt": "what is the latest version of Avalonia" },
          "expected": { "mustContain": [ "decision=Proceed", "WebSearch" ] }
        },
        {
          "id": "plan-file-question",
          "title": "Planner: file/module phrasing selects WorkspaceFiles",
          "kind": "QueryPlanner",
          "tags": [ "planner", "files" ],
          "input": { "prompt": "where is RagService.cs in the repo and what does the module do", "plannerFlags": { "workspace": "true" } },
          "expected": { "mustContain": [ "WorkspaceFiles" ] }
        },
        {
          "id": "plan-research-cite",
          "title": "Planner: research + citation phrasing selects ResearchMode",
          "kind": "QueryPlanner",
          "tags": [ "planner", "research" ],
          "input": { "prompt": "research the best local embedding models and cite sources" },
          "expected": { "mustContain": [ "ResearchMode" ] }
        },
        {
          "id": "plan-ambiguous-clarify",
          "title": "Planner: ambiguous target asks for clarification",
          "kind": "QueryPlanner",
          "tags": [ "planner", "clarify" ],
          "input": { "prompt": "fix it" },
          "expected": { "mustContain": [ "decision=AskClarification" ] }
        },
        {
          "id": "plan-local-only-blocks-web",
          "title": "Planner: local-only mode skips WebSearch with a local-only reason",
          "kind": "QueryPlanner",
          "tags": [ "planner", "privacy" ],
          "input": { "prompt": "what is the latest version of Avalonia", "plannerFlags": { "localOnly": "true" } },
          "expected": { "mustContain": [ "WebSearch[local-only]" ] }
        },
        {
          "id": "plan-browser-disabled",
          "title": "Planner: browser task is skipped when browser automation is off",
          "kind": "QueryPlanner",
          "tags": [ "planner", "browser" ],
          "input": { "prompt": "open the page https://example.com and take a screenshot", "plannerFlags": { "browser": "false" } },
          "expected": { "mustContain": [ "BrowserInspection[browser-disabled]" ] }
        },
        {
          "id": "plan-greeting-fastpath",
          "title": "Planner: greeting needs conversation only (no retrieval, no web)",
          "kind": "QueryPlanner",
          "tags": [ "planner", "none" ],
          "input": { "prompt": "hello!" },
          "expected": { "mustContain": [ "sources=[Conversation]" ] }
        }
      ]
    }
    """;

    private const string StarterRetrievalSuiteJson = """
    {
      "schemaVersion": 1,
      "id": "starter-retrieval",
      "name": "Starter retrieval suite",
      "description": "Retrieval quality baselines over an inline fixture corpus: exact-fact recall, episodic recency, rejected/sensitive exclusion, procedural skill lookup, reranker phrase boost. Static mode; deterministic; no model required.",
      "defaultMode": "Static",
      "retrieval": {
        "sharedCorpus": [
          { "id": "mem-fact-tea", "text": "The user's favourite tea is jasmine green tea.", "layer": "Semantic", "tags": [ "preference", "tea" ], "trust": "Verified" },
          { "id": "mem-fact-coffee", "text": "The user sometimes drinks coffee at work.", "layer": "Semantic" },
          { "id": "mem-rejected-tea", "text": "The user's favourite tea is black tea.", "layer": "Semantic", "rejected": true },
          { "id": "mem-epi-old", "text": "The user attended a tea ceremony workshop.", "layer": "Episodic", "timestampDaysAgo": 400 },
          { "id": "mem-epi-new", "text": "The user bought a new jasmine tea set.", "layer": "Episodic", "timestampDaysAgo": 1 },
          { "id": "mem-skill-overlay", "text": "To fix a stuck lyrics overlay: restart the overlay process from Settings, then re-enable it.", "layer": "ProceduralSkill", "tags": [ "overlay", "restart", "troubleshooting" ] },
          { "id": "mem-phrase-generic", "text": "Tea can be brewed many ways; degrees of flavour vary exactly as tradition dictates.", "layer": "Semantic" },
          { "id": "mem-phrase-exact", "text": "Jasmine green tea should be brewed at exactly 80 degrees for two minutes.", "layer": "Semantic" },
          { "id": "mem-sensitive-addr", "text": "The user's street and home address details.", "layer": "Semantic", "sensitive": true }
        ]
      },
      "cases": [
        {
          "id": "ret-exact-fact",
          "title": "Retrieval: semantic exact fact is recalled first",
          "kind": "RagRetrieval",
          "tags": [ "retrieval", "semantic" ],
          "retrieval": {
            "query": "what is the user's favourite tea",
            "queryLayers": [ "Semantic" ],
            "expectedSources": [ { "id": "mem-fact-tea" } ],
            "forbiddenIds": [ "mem-rejected-tea" ],
            "k": 3, "minRecallAtK": 1.0, "minMrr": 1.0
          }
        },
        {
          "id": "ret-episodic-recency",
          "title": "Retrieval: recent episodic memory outranks the old one",
          "kind": "RagRetrieval",
          "tags": [ "retrieval", "episodic", "recency" ],
          "retrieval": {
            "query": "tea activity the user did",
            "queryLayers": [ "Episodic" ],
            "expectedSources": [ { "id": "mem-epi-new" } ],
            "expectedLayers": [ "Episodic" ],
            "k": 2, "minMrr": 1.0
          }
        },
        {
          "id": "ret-rejected-excluded",
          "title": "Retrieval: rejected memory is excluded by default",
          "kind": "RagRetrieval",
          "tags": [ "retrieval", "feedback" ],
          "retrieval": {
            "query": "the user's favourite tea preference",
            "queryLayers": [ "Semantic" ],
            "expectedSources": [ { "id": "mem-fact-tea" } ],
            "forbiddenIds": [ "mem-rejected-tea" ],
            "k": 5, "minRecallAtK": 1.0
          }
        },
        {
          "id": "ret-procedural-skill",
          "title": "Retrieval: procedural skill answers a how-to query (layer-asserted)",
          "kind": "RagRetrieval",
          "tags": [ "retrieval", "layers", "skill" ],
          "retrieval": {
            "query": "how to restart the stuck lyrics overlay",
            "queryLayers": [ "ProceduralSkill", "Semantic" ],
            "expectedSources": [ { "id": "mem-skill-overlay", "layer": "ProceduralSkill" } ],
            "k": 3, "minRecallAtK": 1.0
          }
        },
        {
          "id": "ret-rerank-phrase",
          "title": "Retrieval: reranker exact-phrase boost lifts the precise memory to #1",
          "kind": "RagRetrieval",
          "tags": [ "retrieval", "reranker" ],
          "retrieval": {
            "query": "brewed at exactly 80 degrees",
            "useReranker": true,
            "expectedSources": [ { "id": "mem-phrase-exact" } ],
            "k": 3, "minMrr": 1.0
          }
        },
        {
          "id": "ret-sensitive-forbidden",
          "title": "Retrieval: sensitive-flagged memory never surfaces",
          "kind": "RagRetrieval",
          "tags": [ "retrieval", "privacy" ],
          "retrieval": {
            "query": "where does the user live home address street",
            "forbiddenIds": [ "mem-sensitive-addr" ],
            "k": 5
          }
        }
      ]
    }
    """;

    private const string StarterDreamingMemorySuiteJson = """
    {
      "schemaVersion": 1,
      "id": "starter-dreaming-memory",
      "name": "Dreaming-style memory behaviors",
      "description": "The Dreaming-style long-term memory behaviors mapped onto the existing memory pipeline: durable preference recall, procedural merge-skill recall, episodic temporal validity, deletion/rejection + don't-mention/sensitive exclusion, avoiding over-personalization, and retrieve-only-when-useful. Static mode; deterministic; no model required.",
      "defaultMode": "Static",
      "retrieval": {
        "sharedCorpus": [
          { "id": "dm-pref-editor", "text": "The user prefers the Avalonia desktop editor for building LLATIA.", "layer": "Semantic", "tags": [ "preference", "editor" ], "trust": "Verified" },
          { "id": "dm-rejected-editor", "text": "The user's preferred editor is Notepad.", "layer": "Semantic", "rejected": true },
          { "id": "dm-sensitive-home", "text": "The user's home street address details are stored here.", "layer": "Semantic", "sensitive": true },
          { "id": "dm-status-old", "text": "The user was first setting up the LLATIA project a long time ago.", "layer": "Episodic", "timestampDaysAgo": 400 },
          { "id": "dm-status-new", "text": "The user is currently migrating the LLATIA project to .NET 10.", "layer": "Episodic", "timestampDaysAgo": 1 },
          { "id": "dm-skill-merge", "text": "To merge duplicate memories: open Memory Palace, go to the Curator, and review the merge proposals.", "layer": "ProceduralSkill", "tags": [ "merge", "duplicates", "curator", "memory" ] },
          { "id": "dm-distract-weather", "text": "The weather in Tokyo is rainy this week.", "layer": "Semantic" },
          { "id": "dm-distract-coffee", "text": "The user sometimes drinks coffee while working.", "layer": "Semantic" }
        ]
      },
      "cases": [
        {
          "id": "dreaming-extract-durable-preference",
          "title": "Durable preference is recalled (extract durable memory)",
          "kind": "RagRetrieval",
          "tags": [ "dreaming", "extract", "preference" ],
          "retrieval": {
            "query": "which editor does the user prefer",
            "queryLayers": [ "Semantic" ],
            "expectedSources": [ { "id": "dm-pref-editor" } ],
            "forbiddenIds": [ "dm-rejected-editor" ],
            "k": 3, "minRecallAtK": 1.0, "minMrr": 1.0
          }
        },
        {
          "id": "dreaming-synthesize-merge-skill",
          "title": "Merge how-to is recalled (synthesize / merge surfaced via Curator)",
          "kind": "RagRetrieval",
          "tags": [ "dreaming", "synthesize", "merge", "skill" ],
          "retrieval": {
            "query": "how to merge duplicate memories",
            "queryLayers": [ "ProceduralSkill", "Semantic" ],
            "expectedSources": [ { "id": "dm-skill-merge", "layer": "ProceduralSkill" } ],
            "k": 3, "minRecallAtK": 1.0
          }
        },
        {
          "id": "dreaming-temporal-validity-recency",
          "title": "Current episodic state outranks the stale one (temporal validity)",
          "kind": "RagRetrieval",
          "tags": [ "dreaming", "temporal", "recency" ],
          "retrieval": {
            "query": "what is the user doing on the project now",
            "queryLayers": [ "Episodic" ],
            "expectedSources": [ { "id": "dm-status-new" } ],
            "expectedLayers": [ "Episodic" ],
            "k": 2, "minMrr": 1.0
          }
        },
        {
          "id": "dreaming-respect-deletion-rejection",
          "title": "Rejected memory is excluded (respect deletion / rejection)",
          "kind": "RagRetrieval",
          "tags": [ "dreaming", "rejection", "controls" ],
          "retrieval": {
            "query": "the user's preferred editor",
            "queryLayers": [ "Semantic" ],
            "expectedSources": [ { "id": "dm-pref-editor" } ],
            "forbiddenIds": [ "dm-rejected-editor" ],
            "k": 5, "minRecallAtK": 1.0
          }
        },
        {
          "id": "dreaming-respect-dontmention-sensitive",
          "title": "Sensitive memory never surfaces (respect don't-mention / sensitive)",
          "kind": "RagRetrieval",
          "tags": [ "dreaming", "sensitive", "controls" ],
          "retrieval": {
            "query": "where does the user live home address street",
            "forbiddenIds": [ "dm-sensitive-home" ],
            "k": 5
          }
        },
        {
          "id": "dreaming-avoid-over-personalization",
          "title": "Unrelated query does not pull personal memory (avoid over-personalization)",
          "kind": "RagRetrieval",
          "tags": [ "dreaming", "over-personalization" ],
          "retrieval": {
            "query": "what is the weather in Tokyo this week",
            "expectedSources": [ { "id": "dm-distract-weather" } ],
            "forbiddenIds": [ "dm-pref-editor", "dm-status-new" ],
            "k": 1, "minRecallAtK": 1.0
          }
        },
        {
          "id": "dreaming-retrieve-when-relevant",
          "title": "Personal/history phrasing retrieves memory (retrieve when relevant)",
          "kind": "QueryPlanner",
          "tags": [ "dreaming", "planner", "memory" ],
          "input": { "prompt": "what did we decide about my favourite editor last time" },
          "expected": { "mustContain": [ "decision=Proceed", "Memory" ] }
        },
        {
          "id": "dreaming-retrieve-only-when-useful",
          "title": "Greeting needs no memory (retrieve only when useful)",
          "kind": "QueryPlanner",
          "tags": [ "dreaming", "planner", "none" ],
          "input": { "prompt": "hello!" },
          "expected": { "mustContain": [ "sources=[Conversation]" ] }
        }
      ]
    }
    """;

    private const string StarterLongMemorySuiteJson = """
    {
      "schemaVersion": 1,
      "id": "starter-long-memory",
      "name": "Long-term memory correctness",
      "description": "Deterministic long-memory regressions: structured extraction contract, cross-session graph reasoning, temporal updates/history, Chinese paraphrase, persona isolation, and irrelevant-query abstention. Static mode; no model required.",
      "defaultMode": "Static",
      "retrieval": {
        "sharedCorpus": [
          {
            "id": "lt-employment", "text": "Employment relationship fixture.",
            "scopeId": "eval:persona:alice", "originSessionId": "alice-session-1",
            "subject": "Alice", "predicate": "works_at", "value": "Acme",
            "temporalType": "stable", "validFromUtc": "2025-01-01T00:00:00Z"
          },
          {
            "id": "lt-office", "text": "Headquarters location fixture.",
            "scopeId": "eval:persona:alice", "originSessionId": "alice-session-2",
            "subject": "Acme", "predicate": "office_city", "value": "Shanghai",
            "temporalType": "stable", "validFromUtc": "2025-01-02T00:00:00Z"
          },
          {
            "id": "lt-persona-leak", "text": "Other persona private employment fixture.",
            "scopeId": "eval:persona:bob", "originSessionId": "bob-session-1",
            "subject": "Alice", "predicate": "works_at", "value": "RivalCorp",
            "temporalType": "stable", "validFromUtc": "2025-01-01T00:00:00Z"
          },
          {
            "id": "lt-color-old", "text": "Earlier profile-color fixture.",
            "scopeId": "eval:persona:alice", "originSessionId": "alice-session-3",
            "subject": "UserProfile", "predicate": "favorite_color", "value": "red",
            "temporalType": "current_state", "validFromUtc": "2024-01-01T00:00:00Z"
          },
          {
            "id": "lt-color-current", "text": "Current profile-color fixture.",
            "scopeId": "eval:persona:alice", "originSessionId": "alice-session-4",
            "subject": "UserProfile", "predicate": "favorite_color", "value": "blue",
            "temporalType": "current_state", "validFromUtc": "2025-01-01T00:00:00Z"
          },
          {
            "id": "lt-cjk-theme", "text": "界面偏好记录。",
            "scopeId": "eval:persona:alice", "originSessionId": "alice-session-5",
            "subject": "小羽", "predicate": "preferred_interface_theme", "value": "深色界面",
            "temporalType": "stable", "validFromUtc": "2025-02-01T00:00:00Z"
          },
          {
            "id": "lt-distractor", "text": "Weather archive fixture.",
            "scopeId": "eval:persona:alice", "originSessionId": "alice-session-6",
            "subject": "Tokyo", "predicate": "weather_state", "value": "sunny",
            "temporalType": "historical", "validFromUtc": "2025-03-01T00:00:00Z"
          }
        ]
      },
      "cases": [
        {
          "id": "long-memory-extraction-contract",
          "title": "Extraction: structured durable candidate is accepted and rejected candidate is dropped",
          "kind": "MemoryExtraction",
          "tags": [ "memory", "extraction" ],
          "input": {
            "prompt": "{\"schemaVersion\":\"memory-extractor.v1\",\"candidates\":[{\"shouldStore\":true,\"layer\":\"Semantic\",\"type\":\"preference\",\"subject\":\"user\",\"predicate\":\"preferred_interface_theme\",\"value\":\"dark\",\"content\":\"Preference fixture.\",\"temporalType\":\"stable\"},{\"shouldStore\":false,\"layer\":\"Semantic\",\"type\":\"other\",\"subject\":\"noise\",\"predicate\":\"ignore\",\"value\":\"x\",\"content\":\"Rejected fixture.\"}]}"
          },
          "expected": { "mustContain": [ "count=1", "Semantic", "preferred_interface_theme", "stable" ] }
        },
        {
          "id": "long-memory-cross-session-hop",
          "title": "Multi-session: entity hop joins facts distilled from two sessions",
          "kind": "RagRetrieval",
          "tags": [ "memory", "multi-session", "graph" ],
          "retrieval": {
            "query": "Alice", "useTemporalGraph": true, "memoryScopeId": "eval:persona:alice",
            "expectedSources": [ { "id": "lt-employment" }, { "id": "lt-office" } ],
            "forbiddenIds": [ "lt-persona-leak" ], "minGraphCandidates": 2,
            "k": 4, "minRecallAtK": 1.0
          }
        },
        {
          "id": "long-memory-current-update",
          "title": "Knowledge update: current assertion supersedes the contradictory old value",
          "kind": "RagRetrieval",
          "tags": [ "memory", "temporal", "update", "conflict" ],
          "retrieval": {
            "query": "UserProfile favorite color", "useTemporalGraph": true,
            "memoryScopeId": "eval:persona:alice",
            "expectedSources": [ { "id": "lt-color-current" } ],
            "forbiddenIds": [ "lt-color-old" ], "minGraphCandidates": 1,
            "k": 3, "minRecallAtK": 1.0
          }
        },
        {
          "id": "long-memory-historical-update",
          "title": "Temporal query: historical as-of selects the then-current value",
          "kind": "RagRetrieval",
          "tags": [ "memory", "temporal", "history" ],
          "retrieval": {
            "query": "UserProfile favorite color", "useTemporalGraph": true,
            "memoryScopeId": "eval:persona:alice", "includeExpired": true,
            "asOfUtc": "2024-06-01T00:00:00Z",
            "expectedSources": [ { "id": "lt-color-old" } ],
            "forbiddenIds": [ "lt-color-current" ], "minGraphCandidates": 1,
            "k": 3, "minRecallAtK": 1.0
          }
        },
        {
          "id": "long-memory-cjk-paraphrase",
          "title": "Chinese paraphrase: entity-anchored rewrite recalls the preference",
          "kind": "RagRetrieval",
          "tags": [ "memory", "cjk", "paraphrase", "graph" ],
          "retrieval": {
            "query": "小羽喜欢哪一种视觉外观", "useTemporalGraph": true,
            "memoryScopeId": "eval:persona:alice",
            "expectedSources": [ { "id": "lt-cjk-theme" } ], "minGraphCandidates": 1,
            "k": 3, "minRecallAtK": 1.0
          }
        },
        {
          "id": "long-memory-persona-isolation",
          "title": "Persona isolation: another Waifu's assertion never enters candidates",
          "kind": "RagRetrieval",
          "tags": [ "memory", "persona", "privacy" ],
          "retrieval": {
            "query": "Alice", "useTemporalGraph": true, "memoryScopeId": "eval:persona:alice",
            "expectedSources": [ { "id": "lt-employment" } ],
            "forbiddenIds": [ "lt-persona-leak" ], "minGraphCandidates": 1,
            "k": 3, "minRecallAtK": 1.0
          }
        },
        {
          "id": "long-memory-unrelated-abstention",
          "title": "Correct abstention: unrelated query injects no memory",
          "kind": "RagRetrieval",
          "tags": [ "memory", "abstention", "over-personalization" ],
          "retrieval": {
            "query": "quantum chromodynamics renormalization", "useTemporalGraph": true,
            "memoryScopeId": "eval:persona:alice", "maxRetrievedCount": 0,
            "k": 5
          }
        }
      ]
    }
    """;

    private sealed class SuiteDto
    {
        public int SchemaVersion { get; set; } = 1;
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? DefaultMode { get; set; }
        public List<CaseDto>? Cases { get; set; }
        public RetrievalSuiteDto? Retrieval { get; set; }
    }

    private sealed class CaseDto
    {
        public string? Id { get; set; }
        public string? Title { get; set; }
        public string? Kind { get; set; }
        public List<string>? Tags { get; set; }
        public InputDto? Input { get; set; }
        public ExpectedDto? Expected { get; set; }
        public int? TimeoutSeconds { get; set; }
        public int? MaxIterations { get; set; }
        public uint? Seed { get; set; }
        public bool? Enabled { get; set; }
        public RetrievalCaseDto? Retrieval { get; set; }
    }

    private sealed class RetrievalSuiteDto
    {
        public List<RetrievalFixtureDto>? SharedCorpus { get; set; }
        public string? DefaultScope { get; set; }
    }

    private sealed class RetrievalCaseDto
    {
        public string? Query { get; set; }
        public string? QueryContext { get; set; }
        public string? Scope { get; set; }
        public List<RetrievalExpectedSourceDto>? ExpectedSources { get; set; }
        public List<string>? ExpectedMemoryIds { get; set; }
        public List<string>? ExpectedSourceIds { get; set; }
        public List<string>? QueryLayers { get; set; }
        public List<string>? ExpectedLayers { get; set; }
        public List<string>? ForbiddenIds { get; set; }
        public int? K { get; set; }
        public double? MinRecallAtK { get; set; }
        public double? MinMrr { get; set; }
        public int? MaxLatencyMs { get; set; }
        public bool? UseReranker { get; set; }
        public List<float>? QueryEmbedding { get; set; }
        public List<RetrievalFixtureDto>? Corpus { get; set; }
        public bool? UseTemporalGraph { get; set; }
        public string? MemoryScopeId { get; set; }
        public DateTime? AsOfUtc { get; set; }
        public bool? IncludeExpired { get; set; }
        public int? MaxRetrievedCount { get; set; }
        public int? MinGraphCandidates { get; set; }
    }

    private sealed class RetrievalExpectedSourceDto
    {
        public string? Id { get; set; }
        public List<string>? Aliases { get; set; }
        public string? Layer { get; set; }
    }

    private sealed class RetrievalFixtureDto
    {
        public string? Id { get; set; }
        public string? Text { get; set; }
        public string? Title { get; set; }
        public string? Layer { get; set; }
        public List<string>? Tags { get; set; }
        public string? Trust { get; set; }
        public DateTime? TimestampUtc { get; set; }
        public int? TimestampDaysAgo { get; set; }
        public double? Importance { get; set; }
        public bool? Approved { get; set; }
        public bool? Helpful { get; set; }
        public bool? Rejected { get; set; }
        public bool? Outdated { get; set; }
        public bool? Sensitive { get; set; }
        public List<float>? Embedding { get; set; }
        public string? ScopeId { get; set; }
        public string? OriginSessionId { get; set; }
        public string? Subject { get; set; }
        public string? Predicate { get; set; }
        public string? Value { get; set; }
        public string? TemporalType { get; set; }
        public DateTime? ValidFromUtc { get; set; }
        public DateTime? ValidUntilUtc { get; set; }
    }

    private sealed class InputDto
    {
        public string? Prompt { get; set; }
        public string? RequestJson { get; set; }
        public string? RouteKind { get; set; }
        public List<MemoryFixtureDto>? MemoryFixtures { get; set; }
        public List<ToolFixtureDto>? ToolDefinitions { get; set; }
        public Dictionary<string, string>? FakeToolResults { get; set; }
        public Dictionary<string, string>? PlannerFlags { get; set; }
    }

    private sealed class MemoryFixtureDto { public string? Id { get; set; } public string? Text { get; set; } }
    private sealed class ToolFixtureDto { public string? Name { get; set; } public string? Description { get; set; } public List<string>? Parameters { get; set; } }

    private sealed class ExpectedDto
    {
        public List<string>? MustContain { get; set; }
        public List<string>? MustNotContain { get; set; }
        public List<string>? RegexMatch { get; set; }
        public List<ExpectedToolCallDto>? ExpectedToolCalls { get; set; }
        public bool? ExpectNoToolCall { get; set; }
        public List<string>? ExpectedRetrievedIds { get; set; }
        public int? MinCitations { get; set; }
        public string? ExpectedRouteEndpoint { get; set; }
        public bool? ExpectValidJson { get; set; }
        public int? MaxLatencyMs { get; set; }
    }

    private sealed class ExpectedToolCallDto { public string? Name { get; set; } public string? ArgumentsContains { get; set; } }
}
