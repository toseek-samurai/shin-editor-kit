// One private, memory-only project. Reuse the standard library, never a previous
// body's bindings. No module resolution through ts.sys, emit, plugins or eval.
const args = { target: ts.ScriptTarget.ES2023, module: ts.ModuleKind.ESNext,
  moduleResolution: ts.ModuleResolutionKind.Bundler, types: [], lib: ["lib.es2023.d.ts"],
  strict: true, noImplicitReturns: true, noUncheckedIndexedAccess: true,
  exactOptionalPropertyTypes: true, erasableSyntaxOnly: true, skipLibCheck: true, noEmit: true };
const file = "/body.ts";
const snapshots = new Map();
let globals, service, current, nativeCheck, version = 0;
function project(libraries) {
  const { read, host, names } = virtualFiles(libraries, args);
  globals = names;
  return ts.createLanguageService({
    ...host, getCompilationSettings: () => args,
    getScriptFileNames: () => [file, ...namesOfFiles(libraries)],
    getScriptVersion: name => name === file ? String(version) : "1",
    getScriptSnapshot(name) {
      if (name === file) return ts.ScriptSnapshot.fromString(current);
      if (!snapshots.has(name)) {
        const data = read(name);
        if (data === undefined) return;
        snapshots.set(name, ts.ScriptSnapshot.fromString(data));
      }
      return snapshots.get(name);
    }
  });
}

function schemaTypes(options) {
  const identifier = /^[a-zA-Z_$][a-zA-Z0-9_$]*$/;
  const aliases = new Set(Object.keys(options.schemas));
  // A generic tuple avoids repeating the element text exponentially on nested arrays.
  let tuple = "__editorNonEmpty";
  while (aliases.has(tuple)) tuple += "_";
  let usesTuple = false;
  let budget = 4096;
  function convert(schema, depth = 0) {
    if (--budget < 0 || depth > 24 || !schema || typeof schema !== "object") return "unknown";
    const type = shape(schema, depth);
    return schema.nullable === true ? type + " | null" : type;
  }
  function shape(schema, depth) {
    const inner = value => convert(value, depth + 1);
    const ref = schema.$ref;
    if (typeof ref === "string" && ref.startsWith("#/$defs/")) {
      const key = ref.slice(8);
      return aliases.has(key) && identifier.test(key) ? key : "unknown";
    }
    if (Object.hasOwn(schema, "const") && (schema.const === null || ["string","number","boolean"].includes(typeof schema.const)))
      return JSON.stringify(schema.const);
    if (schema.type !== "array" && Array.isArray(schema.enum) && schema.enum.length && schema.enum.length <= 256 &&
        schema.enum.every(x => x === null || ["string","number","boolean"].includes(typeof x)))
      return schema.enum.map(x => JSON.stringify(x)).join(" | ");
    if (Array.isArray(schema.anyOf) && schema.anyOf.length) return schema.anyOf.map(inner).join(" | ");
    if (Array.isArray(schema.oneOf) && schema.oneOf.length) return schema.oneOf.map(inner).join(" | ");
    if (Array.isArray(schema.type)) return schema.type.map(type => inner({...schema, type, nullable:false})).join(" | ");
    switch (schema.type) {
      case "integer": return "number";
      case "number": case "boolean": case "string": case "null": return schema.type;
      case "array": {
        const nonEmpty = Number.isInteger(schema.minItems) && schema.minItems > 0;
        usesTuple ||= nonEmpty;
        return (nonEmpty ? tuple : "Array") + "<" + inner(schema.items) + ">";
      }
      case "object": {
        const required = new Set(Array.isArray(schema.required) ? schema.required : []);
        const fields = Object.entries(schema.properties ?? {}).map(([key, child]) =>
          JSON.stringify(key) + (required.has(key) ? "" : "?") + ": " + inner(child));
        if (schema.additionalProperties !== false)
          fields.push("[key:string]: " + (fields.length ? "unknown" : inner(schema.additionalProperties)));
        return fields.length ? "{ " + fields.join("; ") + " }" : "Record<string, never>";
      }
      default: return "unknown";
    }
  }
  const lines = [];
  for (const [name, schema] of Object.entries(options.schemas)) {
    const parts = name.split(".");
    if (parts.length > 2 || !parts.every(x => identifier.test(x))) throw Error();
    const type = "type " + parts.at(-1) + " = " + convert(schema) + ";";
    lines.push(parts.length === 1 ? type : "declare namespace " + parts[0] + " { " + type + " }");
  }
  if (usesTuple) lines.unshift("type " + tuple + "<T> = [T, ...T[]];");
  return { text: lines.join("\n"), helper: usesTuple ? tuple : null };
}

const kinds = { "comment":4, "string":1, "number":2, "keyword":3,
  "identifier":8, "class name":6, "enum name":6, "interface name":6,
  "type parameter name":6, "type alias name":6, "parameter name":7, "bigint":2,
  "regular expression":1 };

// The worker stream is serialized. Only reuse the last acknowledged binding;
// a switch, failed response or restarted process forces a complete host frame.
let binding;
function bind(host) {
  const field = index => host.fields[index];
  for (const fn of host.functions) {
    fn.results = fn.results.map(field);
    for (const parameter of fn.parameters) parameter.fields = parameter.fields.map(field);
  }
  const types = schemaTypes(host.options);
  return { options: host.options, types, ambient: declarations(host, globals) };
}

function handle(r) {
  if (r.libraries) {
    service = project(r.libraries);
    if (process.argv[3]) nativeCheck = (text,returns) => {
      nativeCheck = nativeChecker(process.argv[3], r.libraries, file);
      return nativeCheck(text,returns);
    };
    return true;
  }
  if (r.op === "calls") binding = {options:{allowVoid:false},types:{text:""},ambient:""};
  else if (r.host) binding = bind(r.host);
  const {options:opt, types, ambient} = binding;
  const returnType = opt.output && r.op !== "infer" ? ": Promise<" + opt.output + (opt.allowVoid ? " | void" : "") + ">" : "";
  const prefix = "export {};\n" + types.text + "\n" + ambient +
    "\nasync function __editorBody()" + returnType + " {\n";
  const text = prefix + r.source + "\n}";
  if (text.length > 2000000) throw Error();
  if (text !== current || args.noImplicitReturns === opt.allowVoid) {
    args.noImplicitReturns = !opt.allowVoid;
    current = text;
    version++;
  }
  const start = prefix.length, end = start + r.source.length, at = start + r.offset;
  if (r.op === "rename") return editorRename(service, file, at, r.newName, null, start, end, opt.rules);
  if (r.op === "actions") return editorActions(service, file, at, r.length, start, end);
  if (r.op === "hints") return editorHints(service, file, start, r.source.length);
  if (r.op === "symbols") return editorSymbols(service, file, start, r.source.length, 512);
  if (r.op === "documentation") return editorDocumentation(service, file, start, r.source.length, at);
  const span = s => [s.start-start, s.length];
  const inside = s => s && s.start >= start && s.start + s.length <= end;
  const present = ts.displayPartsToString;
  if (r.op === "completion") {
    const info = service.getCompletionsAtPosition(file, at, { includeCompletionsForModuleExports:false });
    const before = /[\p{L}\p{N}_$]*$/u.exec(text.slice(start, at))[0];
    const after = /^[\p{L}\p{N}_$]*/u.exec(text.slice(at,end))[0];
    return (info?.entries ?? []).filter(e => !e.source && e.name !== "__editorBody" &&
      e.name !== types.helper &&
      e.name.toLowerCase().startsWith(before.toLowerCase())).slice(0,160).map(e => {
        const replacement = e.replacementSpan ?? info.optionalReplacementSpan;
        return [e.name,e.kind,...(inside(replacement) ? span(replacement) :
          [r.offset-before.length, before.length+after.length]),e.insertText ?? e.name];
      });
  }
  if (r.op === "signature") {
    const h = service.getSignatureHelpItems(file, at, undefined);
    if (!h?.items.length) return null;
    const item = h.items[h.selectedItemIndex];
    const parts = item.parameters.map(p => present(p.displayParts));
    const sep = present(item.separatorDisplayParts), left = present(item.prefixDisplayParts);
    const label = left + parts.join(sep) + present(item.suffixDisplayParts);
    const i = h.argumentIndex;
    return [label, i < parts.length ? left.length + parts.slice(0,i).reduce((a,p)=>a+p.length+sep.length,0) : 0,
      parts[i]?.length ?? 0];
  }
  if (r.op === "navigation") {
    const local = d => d.fileName === file && inside(d.textSpan);
    const d = service.getDefinitionAtPosition(file, at)?.find(local);
    if (!d) return null;
    const refs = service.getReferencesAtPosition(file, at) ?? [];
    return [span(d.textSpan),refs.filter(local).slice(0,512).map(x => span(x.textSpan))];
  }
  const program = service.getProgram(), unit = program.getSourceFile(file);
  const checker = program.getTypeChecker();
  const fn = unit.statements.find(s => ts.isFunctionDeclaration(s) && s.name?.text === "__editorBody");
  const issues = [], calls = [];
  function issue(node, message, code=0) {
    issues.push({start:node.getStart(unit),length:node.getWidth(unit),messageText:message,code});
  }
  const inspect = r.op === "analyze" && opt.rules && hostRules(opt.rules,unit,checker,start,issue);
  function visit(n) {
    if (inspect && !ts.isTypeNode(n)) inspect(n);
    if (ts.isCallExpression(n)) {
      let root = n.expression;
      while (ts.isPropertyAccessExpression(root)) root = root.expression;
      if (ts.isIdentifier(root) && !checker.getSymbolAtLocation(root)?.declarations?.some(d =>
          d.getSourceFile() === unit && d.getStart(unit) >= start)) {
        const a = n.expression.getStart(unit), b = n.expression.end;
        if (calls.length < 256) calls.push([a-start,b-a,n.expression.getText(unit).replace(/\s/g,"")]);
      }
    }
    if (opt.restricted && (ts.isImportDeclaration(n) || ts.isImportTypeNode(n) || ts.isImportEqualsDeclaration(n)
        || n.kind === ts.SyntaxKind.ImportKeyword || ts.isDecorator(n) || ts.isEnumDeclaration(n)
        || ts.isModuleDeclaration(n) || n.kind === ts.SyntaxKind.DeclareKeyword))
      issue(n, "Not available in this script host.");
    if (!ts.isTypeNode(n)) ts.forEachChild(n,visit);
  }
  if (fn?.body) visit(fn.body);
  if (r.op === "calls") return calls;
  const syntax = service.getSyntacticDiagnostics(file);
  if (r.op === "infer") {
    if (syntax.length || !fn?.body || fn.end !== text.length) return null;
    const result = checker.getReturnTypeOfSignature(checker.getSignatureFromDeclaration(fn));
    return { ...schemaFor(checker,program,fn,checker.getAwaitedType(result) ?? result),calls };
  }
  const tokens = [], missing = !fn?.body || fn.end !== text.length;
  const classifications = service.getSyntacticClassifications(file,{start,length:r.source.length});
  let last = start, tips = 0;
  for (const {textSpan:s,classificationType:c} of classifications) {
    if (!inside(s) || s.start < last || !s.length) continue;
    let kind = kinds[c], tip = null;
    if (kind === undefined) continue;
    if (kind === 8 && tips++ < 90) {
      const info = service.getQuickInfoAtPosition(file,s.start);
      if (info) {
        tip = present(info.displayParts).slice(0,240);
        if (["type","interface","type parameter"].includes(info.kind)) kind = 6;
        else if (["function","method"].includes(info.kind)) kind = 5;
        else if (info.kind === "property") kind = 0;
      }
    }
    if (opt.restricted && kind === 4 && /@ts-(ignore|nocheck|expect-error)\b/i.test(text.slice(s.start,s.start+s.length)))
      issues.push({...s,messageText:"Diagnostic suppression is disabled.",code:0});
    tokens.push([...span(s),kind,tip]);
    last = s.start+s.length;
  }
  if (missing && !syntax.length)
    issues.push({start:fn?.end ?? start,length:1,messageText:"Expected a function body.",code:0});
  const checked = nativeCheck ? nativeCheck(text,args.noImplicitReturns) :
    [...syntax,...service.getSemanticDiagnostics(file)];
  const occupied = new Set(issues.map(i=>i.start));
  const diagnostics = [...issues,...checked.filter(d=>!occupied.has(d.start))]
    .filter(d => d.start >= start || d.start >= prefix.lastIndexOf("async function"))
    .slice(0,80).map(d => {
      const a = Math.max(start,Math.min(end,d.start));
      return [a-start, Math.min(end-a,d.length ?? 0), d.code, ts.flattenDiagnosticMessageText(d.messageText," ").slice(0,600)];
    }).sort((a,b)=>a[0]-b[0]);
  const folds = service.getOutliningSpans(file).map(f => f.textSpan).filter(inside).map(span);
  return {tokens,diagnostics,folds};
}

async function listen() {
  const lines = require("node:readline").createInterface({input:process.stdin,crlfDelay:Infinity});
  for await (const line of lines) {
    try {
      const response = JSON.stringify(handle(JSON.parse(line)));
      process.stdout.write((Buffer.byteLength(response) <= 1048576 ? response : "null") + "\n");
    } catch { process.stdout.write("null\n"); }
  }
}
listen().catch(() => { process.exitCode = 1; });
