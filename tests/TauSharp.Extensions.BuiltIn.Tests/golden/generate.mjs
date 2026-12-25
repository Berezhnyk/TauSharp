// Records what pi's own code answers, for the tests in GoldenTests.cs to compare with. Run it again to port a newer pi:
//   node golden/generate.mjs <pi repository>   (needs quickjs-wasi in the repository's node_modules)
import { writeFileSync } from "node:fs";
import { pathToFileURL } from "node:url";

const pi = pathToFileURL(process.argv[2].replace(/\/?$/, "/packages/codemode/src/"));
const load = (file) => import(new URL(file, pi));
const { CodemodeSandbox, describeToolOutput, parseCodemodeSource, renderToolSample, schemaToType } = await load("index.ts");
const { codemodeSection, discover, namedNamespaces } = await load("discovery.ts");
const { rankDocuments, tokenize, toolSearchText } = await load("ranking.ts");

const attempt = (run) => { try { return { result: run() }; } catch (error) { return { error: error.message }; } };

// ---- Schemas ----
const str = { type: "string" }, num = { type: "number" };
const obj = (properties, required, more) => ({ type: "object", properties, ...(required && { required }), ...more });
const schemas = [
	true, false, {}, str, { type: "integer" }, { type: ["string", "null"] }, { const: "a" }, { const: null }, { enum: ["a", 1, null, 1.5e21, "é\u2028\"\\"] },
	{ anyOf: [str, num] }, { oneOf: [str, {}] }, { anyOf: [] }, { allOf: [{ anyOf: [str, num] }, { const: 1 }] }, { allOf: [] }, { $ref: "#/defs/x" },
	obj({ city: str, "max-lines": num }, ["city"], { additionalProperties: false }), obj({ b: str }, [], { additionalProperties: num }), obj({ b: str }, [], { additionalProperties: true }),
	{ type: "object", additionalProperties: num }, { type: "object" }, obj({}, undefined, { additionalProperties: false }),
	obj({ weather: { type: "array", description: "look up weather\nfor locations", items: obj({ location: str }, ["location"]) } }, ["weather"]),
	obj({ outer: obj({ inner: { type: "string", description: "Inner" } }, [], { description: "Outer" }) }),
	obj({ timeoutMs: { type: "integer", minimum: 0, maximum: 30000, default: 0, description: "Wait." }, id: { type: "string", pattern: "^[a-z]+$", maxLength: 8 }, tags: { type: "array", items: str, maxItems: 5, uniqueItems: true, deprecated: true }, name: str }, ["id"]),
	obj({ limit: { anyOf: [{ type: "integer", minimum: 1, maximum: 100 }, { type: "null" }], default: null, title: "Limit" } }),
	obj({ n: { anyOf: [{ type: "integer", minimum: 10, maximum: 50, format: "int32" }, { type: "null" }], minimum: 0, maximum: 20, format: "port" } }),
	obj({ n: { type: "integer", minimum: 0, exclusiveMinimum: true, maximum: 10, exclusiveMaximum: false }, m: { anyOf: [{ type: "number", maximum: 5, exclusiveMaximum: true }, { type: "null" }], maximum: 8 } }),
	obj({ config: { type: "object", default: { text: "x".repeat(100) } }, small: { default: { a: [1, 0.1, 1e-7] }, multipleOf: 0.01, readOnly: true, writeOnly: true, examples: [1] } }),
	obj({ sep: { type: "string", pattern: "^[\r\n\u2028\u2029]$", default: "\u2028", description: "a\u2028b */" } }),
	{ type: "object", properties: { item: { $ref: "#/$defs/Item" }, legacy: { $ref: "#/definitions/Legacy" }, remote: { $ref: "https://example.com/schema.json" } }, required: ["item"], $defs: { Item: obj({ id: str, parent: { $ref: "#/$defs/Item" } }, ["id"]) }, definitions: { Legacy: { enum: ["a", "b"] } } },
	{ type: "array", items: str }, { type: "array", prefixItems: [str, num] }, { type: "array", items: [str, num] }, { type: "array" }, { type: "array", items: { anyOf: [str, num] } }, { type: "tuple" },
	obj(Object.fromEntries(Array.from({ length: 50 }, (_, i) => [`field${i}`, str]))),
	obj({ kind: { const: "page" }, items: { type: "array" }, meta: obj({ next: str }, ["next"]) }, ["kind", "items"]),
	{ anyOf: [{ $ref: "#/$defs/Ok" }, obj({ error: str })], $defs: { Ok: obj({ value: {} }, ["value"]) } },
	obj({ a: { $ref: "#/$defs/a~1b" }, b: { $ref: "#/$defs/c~0d" }, c: { $ref: "#/$defs/e%20f" }, d: { $ref: "#" }, e: { $ref: "#/$defs/missing" } }, [], { $defs: { "a/b": str, "c~d": num, "e f": { type: "boolean" } } }),
	obj(Object.fromEntries(["Zeta", "alpha", "Beta", "_x", "a1", "a-b", "é", "10", "2"].map((n) => [n, str]))),
	{ properties: { a: str } }, { items: str }, { additionalProperties: str }, { type: ["object", "array"], properties: { a: str }, items: num },
	obj(Object.fromEntries(Array.from({ length: 40 }, (_, i) => [`r${String(i).padStart(2, "0")}`, { $ref: "#/$defs/s" }])), [], { $defs: { s: obj({ v: num }) } }),
];
const schemaCases = schemas.map((schema) => ({
	schema, type: schemaToType(schema), small: schemaToType(schema, { maxChars: 60 }), output: describeToolOutput("my-tool", schema) ?? null,
	sample: renderToolSample({ name: "my-tool", description: " Does it. ", inputSchema: schema, outputSchema: schema }), search: toolSearchText({ description: "Inspect records", inputSchema: schema }),
}));

// ---- Ranking ----
// Chinese, Japanese and Thai are left out: pi segments words there with ICU, the port uses character pairs.
const texts = ["listIssues for the GitHub_repo", "searches queries HTTPServer", "repo.issues/search:queries", "문서 검색", "Поиск документов", "البحث عن الملفات", "फ़ाइल खोजें", "Éléments cafés", "CAFÉ cafe\u0301", " \t，。!? 😀 ", "v2 utf8 x86_64 classes buses status analysis boxes", "user's don't 3.14 a-b", "getURLForID2Name", "ABCdef GHI"];
const doc = (name, text, namespaceText) => ({ name, text, ...(namespaceText && { namespaceText }) });
const peekaboo = "mcp__peekaboo Peekaboo controls macOS apps by app name.";
const documentSets = [
	[doc("mcp__github__list_issues", "List issues in a repository. state open or closed"), doc("mcp__github__create_pull_request", "Open a pull request."), doc("mcp__linear__search_issues", "Search Linear issues by text."), doc("mcp__docs__search", "Search the documentation."), doc("ru", "Поиск документов"), doc("fr", "Rechercher un café")],
	[doc("mcp__peekaboo__see", "Capture the app window of the peekaboo app and describe the app.", peekaboo), doc("mcp__peekaboo__menu", "Click a menu item of an app.", peekaboo), doc("mcp__peekaboo__app", "Launch, quit, relaunch, focus, hide, or switch applications. Targets an application by name.", peekaboo), doc("mcp__app__queue_read", "Read a queued message of this thread."), doc("mcp__dev-app__thread_read", "Read durable state and a paginated timeline from any thread. The default view returns user messages.")],
	[doc("mcp__peekaboo__app", "Launch, quit, focus, or switch applications by name or bundle identifier."), doc("mcp__peekaboo__see", "Capture the app window and describe the UI elements of the app."), doc("mcp__peekaboo__window", "Move, resize, or close a window of an app."), doc("mcp__peekaboo__image", "Take a screenshot of the screen, an app, or a window.")],
];
const queries = ["issue", "pull requests", "search", "closed", "the", "", "unknown", "документов", "cafe\u0301", "thread_read", "dev_app__thread_read", "mcp__dev-app__thread_read", "Thread_Read", "read", "peekaboo app", "open the peekaboo app tool", "read thread_read state", "describe window", "screenshot window", "describe app", "window", "app name bundle", "mcp"];

// ---- Catalogs ----
const content = { title: "McpContent", ...obj({ type: { enum: ["text", "image"] }, text: str }, ["type"]) };
const mcpResult = (structured) => obj({ content: { type: "array", items: content }, structuredContent: structured }, ["content"]);
const noted = `The item's name, ${"long ".repeat(40)}end.`;
const tool = (name, description, namespace, more) => ({ name, description, inputSchema: obj({}), outputSchema: str, ...(namespace && { namespace }), ...more });
const catalogs = [
	{
		namespaces: [{ name: "mcp__github", description: "GitHub", instructions: "Repositories are owner/name." }, { name: "billing", description: "Invoices", aliases: ["money"] }],
		tools: [
			{ name: "mcp__github__get_release", namespace: "mcp__github", description: "Get the latest release of a repository. Drafts are left out.", inputSchema: obj({ repo: { type: "string", description: "Repository, e.g. octo/cat." } }, ["repo"]), outputSchema: mcpResult(obj({ tag: str, author: obj({ login: str }) })) },
			{ name: "mcp__github__list_issues", namespace: "mcp__github", description: "List issues of a repository.", inputSchema: obj({ repo: str, state: { enum: ["open", "closed"] } }), outputSchema: mcpResult({}) },
			{ name: "list_invoices", namespace: "billing", description: "List invoices of an account.\nPages hold 10; pass next_cursor for the next page.", inputSchema: obj({ account: { type: "string", description: "Account slug" } }, ["account"]), outputSchema: obj({ amount: { type: "integer", description: "Cents" } }) },
			{ name: "read", description: "Read a file.", inputSchema: obj({ path: str }) },
			{ name: "shop_create", description: "Create an item. Then */ more", inputSchema: obj({ item: { title: "Item", ...obj({ name: { type: "string", description: noted } }) } }) },
		],
	},
	{ namespaces: [], tools: [{ name: "copy", description: "Copy.", inputSchema: obj({ from: { $ref: "#/$defs/Place" }, to: { $ref: "#/$defs/Place" } }, [], { $defs: { Place: { title: "Place", ...obj({ path: { type: "string", description: "Path" } }) } } }) }] },
	{ namespaces: [{ name: "big", instructions: "Read this. ".repeat(60) }], tools: Array.from({ length: 300 }, (_, i) => ({ name: `big__tool_${i}`, namespace: "big", description: `Tool number ${i} does a thing with a long description of what exactly it does.`, inputSchema: obj({ id: str }) })) },
	{ namespaces: [{ name: "notes" }, { name: "books" }], tools: [tool("notes__list", "notes__list.", "notes"), tool("notes__read", "notes__read.", "notes"), tool("books__list", "books__list.", "books"), tool("list", "All lists."), tool("notes_list", "Single.")] },
	{
		namespaces: [{ name: "mcp__github", description: "GitHub server", instructions: "Long usage guide." }, { name: "mcp__docs" }],
		tools: [tool("read_notes", "Read notes."), ...["a", "b", "c"].map((s) => tool(`mcp__github__${s}`, `GitHub ${s}.`, "mcp__github")), tool("mcp__docs__search", "Search docs.", "mcp__docs"), tool("mcp__docs__long", "Long ".repeat(200), "mcp__docs"), tool("my-tool", "Dashes.")],
	},
	{ namespaces: Array.from({ length: 100 }, (_, i) => ({ name: `ns${i}`, description: "x".repeat(400) })), tools: [] },
	{ namespaces: [{ name: "mcp__blender", description: "Blender", pending: true }, { name: "mcp__docs", pending: true }], tools: [tool("mcp__docs__search", "Search.", "mcp__docs")] },
	{ namespaces: [], tools: [] },
];
const calls = [
	["api", ["GitHub"]], ["api", ["mcp__github"]], ["api", ["money"]], ["api", ["big"]], ["api", ["big", "tool_7"]], ["api", [["tool_7", "tool_8"]]], ["api", [{ tool: "x" }]], ["api", []], ["api", [null, 5]], ["api", ["billing.list_invoices"]], ["api", ["list_invoices"]],
	["api", [{ query: "create item" }, "shop_create"]], ["api", ["shop_create", { query: "create item" }]], ["api", ["copy", "copy"]], ["api", [{ query: "copy" }, "copy"]], ["api", ["notes.list"]], ["api", ["Notes/list"]], ["api", ["list"]], ["api", ["notes_list"]],
	["api", [{ query: "repository issues release invoices file" }]], ["api", ["latest release"]], ["api", [{ namespace: "billing" }]], ["api", [{ query: "invoices", namespace: "billing" }]], ["api", [{ query: "x", namespace: "nope" }]], ["api", [{ query: "tool number", namespace: "big", limit: 3 }]],
	["api", [{ query: "invoices account", limit: 1 }]], ["api", [{ query: "latest release", limit: 1 }]], ["api", ["mcp__blender"]], ["api", [{ query: "search" }]], ["api", [{ query: "zzz" }]], ["api", ["Docs.Search"]], ["api", ["search the docs"]],
	["searchTools", ["drafts", { namespace: "github" }]], ["searchTools", ["owner name", { namespace: "github" }]], ["searchTools", ["search", { limit: 2 }]], ["searchTools", [1]], ["searchTools", ["q", { limit: 0 }]], ["searchTools", ["q", { namespace: 1 }]],
	["describeTool", ["read"]], ["describeTool", ["my_tool"]], ["describeTool", ["nope"]], ["describeTool", []], ["describeNamespace", ["money"]], ["describeNamespace", ["mcp__github"]], ["describeNamespace", ["GitHub"]], ["describeNamespace", ["nope"]],
];
// Parsed like tools from a server: equal schemas are separate objects.
const catalogCases = JSON.parse(JSON.stringify(catalogs)).map((catalog) => ({
	catalog,
	sections: [[0, []], [170, []], [400, []], [1e6, []], [0, ["mcp__docs__long", "read"]]].map(([budget, inline]) => ({ budget, inline, text: codemodeSection(catalog, budget, new Set(inline)) ?? null })),
	calls: calls.map(([global, args]) => ({ global, args, ...attempt(() => discover(catalog, global, args)), named: attempt(() => namedNamespaces(catalog, global, args).map((n) => n.name)).result ?? null })),
}));

// ---- Script source ----
const sources = ["text('hi')", "// just a comment\nreturn 1", '// @options: {"timeout_ms": 10}\nconst a = 1;\ntext(a)', '  // @options:{"max_output_tokens":0,"timeout_ms":1500}\r\ntext(1)', "// @options: {}\ntext(1)", "// @optionsx {}\ntext(1)", 'text("// @options: {}")', '// count\n// @options: {"timeout_ms": 1000}\nwhile (true) {}', '\n  // @options: {"timeout_ms": 1000}\nx', 'text(1)\r\n// @options: {"timeout_ms": 1}', '// @options: {"timeout_ms": 1}\ntext(1)\n// @options: {"timeout_ms": 2}', "", "  \n", "// @options:\ntext(1)", "// @options: {timeout_ms: 1}\ntext(1)", "// @options: [1]\ntext(1)", '// @options: {"yield": 1}\ntext(1)', '// @options: {"max_output_tokens": 1.5}\ntext(1)', '// @options: {"max_output_tokens": -1}\ntext(1)', '// @options: {"timeout_ms": 0}\ntext(1)', '// @options: {"timeout_ms": 1e10}\ntext(1)', '// @options: {"timeout_ms": 1}', '// @options: {"timeout_ms": 1}\n  \n'];

// ---- Scripts ----
const PNG = "iVBORw0KGgo=", JPEG = "/9j/4A==", GIF = "R0lGODlh", WEBP = "UklGRgAAAABXRUJQ";
const echo = { name: "echo" }, value = (name, returns, description) => ({ name, returns, ...(description !== undefined && { description }) }), fail = { name: "fail", error: "tool exploded" };
const image = (data) => `() => image(${JSON.stringify(data)})`;
const members = [value("mcp__radius__members_list", "members"), value("mcp__radius__orgs_list", "orgs")];
const docs = [value("mcp__radius__members_list", "members"), value("mcp__docs__list", "listed")], pending = ["mcp__docs", "mcp__docs__deep"];
const close = [echo, value("e-cho", ""), value("web-search", "")];
const show = (expression) => `try { return ${expression}; } catch (error) { return error.name + ": " + error.message; }`;
const scripts = [
	{ code: "return { a: 1, b: [true, 'x'] }" }, { code: "return 'plain'" }, { code: "" }, { code: "return undefined" }, { code: "return null" }, { code: "return () => 1" }, { code: "const x = await Promise.resolve(41); return x + 1" },
	...["const tools", "let tools", "const console", "let console"].map((d) => ({ tools: [echo], code: `${d} = await globalThis.tools.echo("local"); text(${d.split(" ")[1]}); globalThis.console.log("global"); return await globalThis.tools.echo("global");` })),
	{ code: `console.log("hello", 1, { a: 1 }); text({ json: true }); text(undefined); text(7); image("data:image/png;base64,${PNG}"); image({ image_url: "data:image/jpeg;base64,${JPEG}" }); image({ type: "image", data: "${GIF}", mimeType: "image/gif" }); image("data:image/png;base64,${WEBP}"); image({ type: "image", data: "${PNG}" }); return null;` },
	{ code: 'console.log("avg", 0 / 0, 1 / 0, -1 / 0, { a: 1 }); text(0 / 0); console.warn(undefined, null, "x", [1, [2]], Symbol("s"), 10n, () => 1); console.info(); console.debug(new Map([[1, 2]]), new Set([1]), new Date(0), /a/g); console.log("%s and %d", "a", 5);' },
	{ code: "throw NaN" }, { code: "throw undefined" }, { code: "throw null" }, { code: "throw 'text'" }, { code: "throw { code: 7 }" }, { code: "throw Symbol('x')" }, { code: "try { JSON.stringify(10n); } catch (e) { return e.name; }" },
	{ code: `const errors = []; for (const run of [${[image(""), image("https://example.com/a.png"), image("data:image/png,raw"), image({ type: "text", text: "x" }), image({ type: "image", data: "" }), image(42), image("data:image/png;base64,AAAA!"), image("data:image/png;base64,AAAAA"), image("data:image/png;base64,AA=A"), image("data:image/png;base64,"), image("data:image/png;base64,AAAA\n[Output truncated]"), image({ type: "image", data: "AAAA!", mimeType: "image/png" }), image("data:image/png;base64,AAAA"), image("data:image/jpeg;base64,/9j/9w==")].join(", ")}]) { try { run(); errors.push("no error"); } catch (error) { errors.push(error.name + ": " + error.message); } } return errors;` },
	{ code: 'image("data:image/png;base64,iVBORw0K\\r\\nGgo=\\n"); image("data:image/png;base64,iVBORw0KGgoA" + "QUJD".repeat(50000));' },
	{ tools: [echo], code: 'text("before"); store("k", 1); await tools.echo(1); try { exit(); } catch {} text("after"); return "unreachable";' },
	{ code: 'text("partial"); throw new Error("boom")' }, { code: "const a = 1;\nthrow new TypeError('boom ' + a)" }, { code: "class E extends Error { constructor(m) { super(m); this.name = 'E'; } } throw new E('mine')" }, { code: "throw new AggregateError([new Error('a')], 'many')" }, { code: "throw new Error('outer', { cause: new Error('inner') })" },
	{ tools: [{ name: "add", add: true }], code: "const first = await tools.add({ a: 1, b: 2 }); const second = await tools.add({ a: first.sum, b: 10 }); return second.sum;" },
	{ tools: [echo, value("delay", 5)], code: "const [a, b, c] = await Promise.all([tools.delay(1), tools.delay(2), tools.echo(3)]); return { values: [a, b, c], names: Object.keys(tools) };" },
	{ tools: [value("my-tool", "dash", "Dashes"), value("my_tool", "underscore", "Shadowed"), value("mcp__docs__search", "mcp"), value("1st", 1), value("class", 2), value("a b.c", 3)], code: 'try { ALL_TOOLS.push({}); } catch {} return { all: ALL_TOOLS, names: Object.keys(tools), calls: [await tools.my_tool(), await tools["my-tool"](), await tools.mcp__docs__search()] };' },
	{ tools: [echo], code: "return [await tools.echo(), await tools.echo(null), await tools.echo(1, 2), await tools.echo({ a: undefined, d: new Date(0), n: NaN })]" }, { tools: [echo], code: "try { await tools.echo({ big: 1n }); } catch (e) { return e.name; }" }, { tools: [echo], code: "const c = {}; c.c = c; try { await tools.echo(c); } catch (e) { return e.name; }" },
	{ tools: [fail], code: "try { await tools.fail(); return 'no error'; } catch (error) { return { isError: error instanceof Error, name: error.name, message: error.message }; }" }, { tools: [fail], code: "await tools.fail()" },
	{ tools: [fail, echo], code: "return await Promise.allSettled([tools.fail(), tools.echo(1)]).then((r) => r.map((x) => [x.status, x.value, x.reason?.message]))" },
	{ code: "return await tools.missing()" }, { tools: [echo, value("web-search", "found")], code: "return [tools.Echo === tools.echo, await tools.WebSearch({})];" }, { tools: [members[0]], code: "return await tools.mcp__radius.MembersList();" }, { globals: [value("models.classify", "classified")], code: "return await models.Classify();" },
	...["tools.Echo", "tools.search", "tools.nothing", "['echo' in tools, 'nothing' in tools, String(tools.toString), JSON.stringify(tools)]"].map((e) => ({ tools: close, code: show(e) })),
	{ tools: [echo], globals: [{ ...value("api", ""), spread: true }], code: show("tools.billing") },
	{ code: 'const text = text("a"); return text;' }, { code: "const value = later; const later = 1; return value;" }, { code: "return nothing.at.all" }, { code: "return undefinedName" },
	{ tools: members, code: "return { calls: [await tools.mcp__radius.members_list(), await tools.mcp.radius.orgs_list(), await tools.mcp.radius__orgs_list()], truthy: Boolean(tools.mcp__radius), same: tools.mcp__radius === tools.mcp.radius, listed: ['mcp__radius' in tools, Object.keys(tools)], members: Object.keys(tools.mcp__radius) };" },
	...["tools.mcp__radius.member_list", 'await tools.mcp__radius({ query: "members" })', "tools.mcp__radiu"].map((e) => ({ tools: members, code: show(e) })),
	{ tools: docs, pending, code: 'return [await tools.mcp__docs__search({ q: 1 }), await tools.mcp__docs.search({ q: 2 }), await tools.mcp.docs.search({ q: 3 }), await tools.MCP.Docs.Search({ q: 4 }), await tools.MCP__Docs__Search({ q: 5 }), await tools.mcp.docs.List(), await tools.MCP.Radius.members_list(), await tools.mcp.docs.deep.x({ q: 6 }), await tools.mcp.docs.a.b({ q: 7 }), "mcp__docs__search" in tools];' },
	...["await tools.mcp__docs__deep({})", "await tools.mcp({})", "tools.mcp__other__search"].map((e) => ({ tools: docs, pending, code: show(e) })), { tools: docs, code: show("tools.mcp__docs__search") },
	{ tools: [value("mcp__docs__search", "found")], code: "return [await tools.MCP.Docs.Search(), await tools.mcp.DOCS.search()];" },
	{ store: { counter: 41, old: "x" }, code: 'const seen = load("counter"); store("counter", seen + 1); store("list", [1, { a: null }]); store("old", undefined); return [seen, load("counter"), load("missing"), load("old")];' },
	{ store: { obj: { a: 1 } }, code: 'const value = load("obj"); value.a = 2; const kept = { b: 1 }; store("kept", kept); kept.b = 2; return [load("obj").a, load("kept").b];' },
	{ code: 'const attempt = (fn) => { try { fn(); return "ok"; } catch (error) { return error.name + ": " + error.message; } }; return [attempt(() => store(1, "x")), attempt(() => load({})), attempt(() => store("fn", () => 1)), attempt(() => store("big", "x".repeat(300 * 1024))), attempt(() => { for (let i = 0; i < 8; i++) store("k" + i, "x".repeat(200 * 1024)); })];' }, { code: 'store("k", 1); throw new Error("no")' },
	{ tools: [echo], globals: [value("attach", null)], code: 'await attach({ ref: 1 }); attach("not awaited"); return [typeof attach, typeof globalThis.attach, await tools.echo(2)];' },
	{ globals: [{ name: "models.list", spread: true }, { name: "models.first" }], code: 'const l = [await models.list("classifier", undefined, 3), await models.list()]; try { models.extra = 1; } catch {} return [l, Object.keys(models), await models.first("a", "ignored"), "extra" in models];' },
	{ globals: [value("models.classify", 1), value("models.generateImages", 1)], code: "await models.generateImage();" },
	{ tools: [echo], code: "await tools.echo(1); await new Promise(() => {}); return 'never'" }, { tools: [echo], code: "tools.echo(2); return 'early'" },
	...["text(s)", "console.log(s)", 'image("data:image/png;base64," + p)'].map((print) => ({ summary: true, code: `const s = "x".repeat(1 << 20); const p = "iVBORw0KGgoA" + "A".repeat(1 << 20); for (;;) { try { ${print}; } catch {} }` })), { summary: true, code: 'for (;;) text("");' },
	{ code: "let depth = 0; function dive() { depth++; dive(); } try { dive(); } catch (error) { return [error.name, depth > 1000]; }" },
	{ code: "return [typeof process, typeof require, typeof module, typeof setTimeout, typeof fetch, typeof WebAssembly, typeof std, typeof os, typeof globalThis.constructor, typeof System, typeof importNamespace, typeof clr]" },
	{ tools: [echo], code: 'return [eval("typeof process"), new Function("return typeof process")(), tools.echo.constructor("return typeof require")(), (async () => {}).constructor("return typeof setTimeout")() instanceof Promise];' },
	{ tools: [echo], code: 'Array.prototype.toJSON = () => null; Object.prototype.toJSON = () => 5; Promise.prototype.then = () => {}; Map.prototype.get = () => undefined; globalThis.JSON = { stringify: () => "x", parse: () => "x" }; store("k", [1]); return [await tools.echo([2]), JSON.stringify({ a: 1 })];' },
	{ code: 'return [Object.getPrototypeOf(function* () {}).prototype, Object.getPrototypeOf(async function () {}), Object.getPrototypeOf(Int8Array).prototype, Object.getPrototypeOf([][Symbol.iterator]()), Object.getPrototypeOf(Object.getPrototypeOf([][Symbol.iterator]())), Object.getPrototypeOf(new Map()[Symbol.iterator]()), Object.getPrototypeOf(/a/[Symbol.matchAll](""))].map((object) => Object.isFrozen(object));' },
	{ code: 'const object = {}; object.toString = () => "custom"; function Legacy() {} Legacy.prototype = Object.create(Error.prototype); Legacy.prototype.constructor = Legacy; const bare = new Error(); bare.message = "set later"; class MyError extends Error { constructor(message) { super(message); this.name = "MyError"; } } let patched = "silent"; try { Error.prototype.name = "Patched"; } catch (error) { patched = error.constructor.name; } return [String(object), new Legacy().constructor === Legacy, bare.message, new MyError("x").name, Error.prototype.name, patched];' },
	{ code: "const error = new Error('x'); error.message = 42; throw error;" }, { tools: [echo], code: `try { tools.echo = () => 'nope'; } catch {} try { tools.extra = () => 'nope'; } catch {} try { globalThis.tools = null; } catch {} return ["extra" in tools, await tools.echo('still')];` },
	// Everyday JavaScript that models write.
	{ code: 'const rows = "b,2\\na,1\\nb,3".split("\\n").map((l) => l.split(",")); const sums = {}; for (const [k, v] of rows) sums[k] = (sums[k] ?? 0) + Number(v); return Object.entries(sums).sort(([a], [b]) => a.localeCompare(b)).map(([k, v]) => `${k}=${v.toFixed(1)}`).join(";");' },
	{ code: 'const text2 = "2026-01-02 err 5\\n2026-01-03 ok 7"; return [...text2.matchAll(/^(?<date>\\d{4}-\\d\\d-\\d\\d) (?<s>\\w+) (\\d+)$/gm)].map((m) => ({ ...m.groups, n: +m[3] }));' },
	{ code: 'const g = Object.groupBy([1, 2, 3, 4], (n) => n % 2 ? "odd" : "even"); return [g, [3, 1, 2].toSorted(), [1, 2, 3].at(-1), [[1], [2, [3]]].flat(Infinity), "a-b-c".replaceAll("-", "+"), structuredCloneTest()]; function structuredCloneTest() { return [typeof structuredClone, typeof btoa, typeof atob, typeof TextEncoder, typeof URL, typeof crypto, btoa("a\\xff"), atob("YWI"), (() => { try { atob("*"); } catch { return "invalid"; } })()]; }' },
	{ code: 'async function* pages() { for (let i = 0; i < 3; i++) yield await Promise.resolve(i); } const out = []; for await (const p of pages()) out.push(p); return [out, new Set([1, 2]).union(new Set([3])).size, Array.from({ length: 3 }, (_, i) => i * 2), "x".padStart(3, "ab"), "ab".repeat(2), (1234.5).toLocaleString === undefined, parseInt("12px"), JSON.stringify({ a: [1, { b: 2 }] }, null, 2), JSON.stringify("\\u2028é\\ud800")];' },
	{ code: 'label: for (const a of [1, 2]) { for (const b of [1, 2]) { if (b === 2) continue label; text(a, b); } } const { a = 5, ...rest } = { b: 1, c: 2 }; let n = null; n ??= 3; return [a, rest, n, typeof rest?.d?.e, 2 ** 10, 0.1 + 0.2, 1e21, -0, 5 / 3, 123456789012345680000];' },
	{ code: 'return [String([1, [2, 3]]), String({}), `${[1, 2]}`, [null, undefined, 1].join("-"), [1, 2, 3].toString(), new Date(86400000).toISOString(), encodeURIComponent("a b&é"), Number("0x1f"), "ß".toUpperCase(), "İ".normalize("NFD").length, [..."a😀b"].length];' },
	{ code: 'const c = []; c.push(c); const s = {}; s.a = s; return [c.length, (() => { try { JSON.stringify(s); } catch (e) { return e.name; } })()];' },
];
async function runScript({ code, tools = [], globals = [], pending: pendingNamespaces, store }) {
	const make = (t) => ({ ...t, execute: (args) => { if (t.error) throw new Error(t.error); if (t.add) return { sum: args.a + args.b }; return "returns" in t ? (t.returns ?? undefined) : args; } });
	const sandbox = new CodemodeSandbox({ tools: tools.map(make), globals: globals.map(make), timeoutMs: 20000 });
	try { return await sandbox.execute(code, { store, pendingNamespaces, executePending: pendingNamespaces && (async (name, args) => ({ name, args })) }); } finally { await sandbox.close(); }
}
const withoutStack = (text) => text.split("\n").filter((line) => !/^ {4}at /.test(line)).join("\n");
const scriptCases = [];
for (const script of scripts) {
	const r = await runScript(script);
	const output = script.summary ? { items: r.output.length, chars: r.output.reduce((n, o) => n + (o.text ?? o.data).length, 0) }
		: r.output.map((o) => (o.type === "image" ? { image: o.mimeType, data: o.data } : { [o.console ? "console" : "text"]: withoutStack(o.text) }));
	scriptCases.push({ ...script, expected: { ok: r.ok, output, ...(r.ok ? { value: r.value, writes: r.storeWrites } : { error: { kind: r.error.kind, name: r.error.name, message: r.error.message } }) } });
}

const golden = {
	schemas: schemaCases, tokens: texts.map((text) => ({ text, tokens: tokenize(text) })),
	rankings: documentSets.flatMap((documents, set) => queries.flatMap((query) => [1, 8].map((limit) => ({ set, query, limit, names: rankDocuments(query, documents, limit) })))), documentSets,
	catalogs: catalogCases, sources: sources.map((input) => ({ input, ...attempt(() => parseCodemodeSource(input)) })), scripts: scriptCases,
};
writeFileSync(new URL("golden.json", import.meta.url), JSON.stringify(golden, null, "\t") + "\n");
console.log(`${schemaCases.length} schemas, ${catalogCases.length} catalogs, ${scriptCases.length} scripts`);
