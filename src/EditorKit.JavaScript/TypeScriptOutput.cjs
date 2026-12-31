// Standalone helper for one explicit request. No project, plugins or JS evaluation.
const fs = require("node:fs");
const path = require("node:path");
const ts = require(process.argv[1]);

// Only vocabulary tokens and quoted property names enter the declaration file.
// Never splice a host type label or document text into executable code.
function declarations({ members, functions, options }, globals) {
  const node = () => ({ fields: new Map() });
  const roots = node();
  function child(parent, key) {
    if (!parent.fields.has(key)) parent.fields.set(key, node());
    return parent.fields.get(key);
  }
  function at(parent, name) {
    if (!name || name.length > 1024) throw Error();
    const segments = name.split(".");
    if (segments.length > 48) throw Error();
    for (const part of segments) {
      const key = part.replace(/(\[\])+$/, "");
      parent = child(parent, key);
      for (let i = key.length; i < part.length; i += 2) parent = parent.element ??= node();
    }
    return parent;
  }
  function add(parent, field) {
    let here = at(parent, field.Path);
    if (field.Key != null) here = child(here, field.Key);
    here.kind = field.Type;
    if (options && field.AmbientType && /^[A-Za-z_$][A-Za-z0-9_$]*$/.test(field.AmbientType) &&
        globals.has(field.AmbientType)) here.ambient = field.AmbientType;
    here.additional = field.AdditionalProperties;
    here.optional = !field.Required && field.Type !== "namespace";
  }
  for (const member of members) add(roots, member);
  for (const fn of functions) {
    const here = at(roots, fn.Path);
    here.reply = node();
    here.reply.kind = fn.ReturnType;
    here.async = fn.IsAsync;
    if (fn.parameters) here.parameters = fn.parameters.map((p,i) => {
      const arg = node();
      if (options && p.schemaType && Object.hasOwn(options.schemas, p.schemaType)) arg.kind = p.schemaType;
      for (const field of p.fields) add(arg,field);
      return "arg" + i + (p.optional ? "?" : "") + ": " + render(arg);
    });
    for (const field of fn.results) add(here.reply, field);
  }
  function render(shape, depth = 0) {
    if (depth > 48) return "unknown";
    if (shape.ambient) return shape.ambient;
    const nested = item => render(item, depth + 1);
    if (shape.reply) {
      const result = nested(shape.reply);
      return "(" + (shape.parameters?.join(", ") ?? "...args: unknown[]") + ") => " +
        (shape.async ? "Promise<" + result + ">" : result);
    }
    if (options && shape.kind && Object.hasOwn(options.schemas,shape.kind)) return shape.kind;
    const properties = Array.from(shape.fields,
      ([name, item]) => JSON.stringify(name) + (item.optional ? "?" : "") + ": " + nested(item));
    if (shape.additional) properties.push("[key: string]: unknown");
    const record = properties.length ? "{ " + properties.join("; ") + " }" : null;
    const kinds = (shape.kind ?? "").split("|").map(k => k.trim());
    const element = shape.element ? nested(shape.element) : "unknown";
    const types = kinds.map(kind => {
      if (kind === "null" || kind === "undefined" || kind === "void") return kind;
      if (options && kind === "function") return "((...args: unknown[]) => unknown)";
      if (shape.element || kind === "array") return "Array<" + element + ">";
      if (record) return record;
      if (kind === "string" || kind === "number" || kind === "boolean") return kind;
      if (kind === "object") return shape.additional === false ? "{}" : "{ [key: string]: unknown }";
      if (kind === "integer") return "number";
      if (kind === "UUID") return "string";
      return "unknown";
    });
    return [...new Set(types)].join(" | ");
  }
  const lines = [];
  for (const [name, root] of roots.fields) {
    if (globals.has(name)) continue;
    if (!/^[A-Za-z_$][A-Za-z0-9_$]*$/.test(name)) continue;
    lines.push("declare const " + name + ": " + render(root) + ";");
  }
  return lines.join("\n");
}

function inspect(request) {
  const filename = "/body.ts";
  const options = {
    moduleResolution: ts.ModuleResolutionKind.Node10,
    target: ts.ScriptTarget.ESNext, module: ts.ModuleKind.ESNext, noEmit: true,
    strictNullChecks: true, types: [], skipLibCheck: true, lib: ["lib.es2023.d.ts"]
  };
  const {files, host, names} = virtualFiles(request.libraries, options);
  const text = "export {};\n" + declarations(request, names) +
    "\nasync function __editorBody() {\n" + request.source + "\n}";
  files.set(filename, text);
  const program = ts.createProgram([filename, ...namesOfFiles(request.libraries)], options, host);
  const file = program.getSourceFile(filename);
  if (!file || !files.has("/lib/lib.es2023.d.ts") || program.getSyntacticDiagnostics(file).length) throw Error();
  const fn = file.statements.at(-1);
  if (!ts.isFunctionDeclaration(fn) || fn.name?.text !== "__editorBody") throw Error();
  const checker = program.getTypeChecker();
  const result = checker.getReturnTypeOfSignature(checker.getSignatureFromDeclaration(fn));
  return schemaFor(checker, program, fn, checker.getAwaitedType(result) ?? result);
}

function namesOfFiles(libraries) { return Object.keys(libraries).map(n => "/" + n); }

function virtualFiles(declared, options) {
  // The compiler host can read only its own standard library. Imports and
  // triple-slash references cannot resolve paths in the user's workspace.
  const libraries = new Map();
  const globals = new Set();
  for (const [relative, contents] of Object.entries(declared ?? {})) {
    const name = "/" + relative;
    const unit = ts.createSourceFile(name, contents, options.target);
    // Ambient host declarations supersede generic completion labels. A
    // module's private declarations never replace the script's vocabulary.
    if (!ts.isExternalModule(unit)) {
      for (const statement of unit.statements) {
        if (ts.isVariableStatement(statement)) {
          for (const decl of statement.declarationList.declarations)
            if (ts.isIdentifier(decl.name)) globals.add(decl.name.text);
        } else if (statement.name && ts.isIdentifier(statement.name)) globals.add(statement.name.text);
      }
    }
    libraries.set(name, contents);
  }
  const files = libraries;
  const directory = path.dirname(process.argv[1]);
  function read(name) {
    if (files.has(name)) return files.get(name);
    if (!/^\/lib\/lib\.[a-z0-9.]+\.d\.ts$/.test(name)) return undefined;
    const local = path.join(directory, path.basename(name));
    if (!fs.existsSync(local)) return undefined;
    const content = fs.readFileSync(local, "utf8");
    files.set(name, content);
    return content;
  }
  const host = {
    getSourceFile(name, version) {
      const body = read(name);
      return body === undefined ? undefined : ts.createSourceFile(name, body, version, true);
    },
    fileExists: name => read(name) !== undefined, readFile: read,
    getCurrentDirectory: () => "/", getDefaultLibLocation: () => "/lib",
    getDefaultLibFileName: () => "/lib/lib.es2023.d.ts", getDirectories: () => [],
    getCanonicalFileName: name => name, useCaseSensitiveFileNames: () => true,
    writeFile() { throw Error(); }, getNewLine: () => "\n"
  };
  return {files,read,host,names:globals};
}

function schemaFor(checker, program, site, result) {
  const stack = new Set();
  let remaining = 500;
  let incomplete = false;
  function unknown() { incomplete = true; return {}; }
  function choices(list, depth) {
    const seen = new Map();
    for (const type of list) {
      const value = visit(type, depth);
      if (!Object.keys(value).length) return unknown();
      seen.set(JSON.stringify(value), value);
    }
    if (!seen.size) return unknown();
    return seen.size === 1 ? seen.values().next().value : { anyOf: [...seen.values()] };
  }
  function visit(t, depth) {
    if (!t || --remaining < 0 || depth > 12 || stack.has(t)) return unknown();
    const F = ts.TypeFlags;
    if (t.flags & F.StringLike) return { type: "string" };
    if (t.flags & F.NumberLike) return { type: "number" };
    if (t.flags & F.BooleanLike) return { type: "boolean" };
    if (t.flags & F.Null) return { type: "null" };
    stack.add(t);
    try {
      if (t.isUnion()) return choices(t.types, depth + 1);
      if (checker.isArrayType(t))
        return { type: "array", items: visit(checker.getTypeArguments(t)[0], depth + 1) };
      if (!(t.flags & F.Object) || checker.isTupleType(t) || t.getCallSignatures().length ||
          t.getConstructSignatures().length || t.isClass() ||
          t.symbol?.declarations?.some(d => program.isSourceFileDefaultLibrary(d.getSourceFile()))) return unknown();
      const fields = checker.getPropertiesOfType(t);
      if (fields.length > 200) return unknown();
      const properties = Object.create(null);
      const required = [];
      for (const field of fields) {
        const optional = !!(field.flags & ts.SymbolFlags.Optional);
        const value = checker.getTypeOfSymbolAtLocation(field, site);
        if (!optional) required.push(field.name);
        properties[field.name] = optional && value.isUnion()
          ? choices(value.types.filter(x => !(x.flags & ts.TypeFlags.Undefined)), depth + 1)
          : visit(value, depth + 1);
      }
      const shape = { type: "object", properties };
      if (required.length) shape.required = required;
      const indexed = checker.getIndexTypeOfType(t, ts.IndexKind.String);
      if (indexed) shape.additionalProperties = visit(indexed, depth + 1);
      return shape;
    } finally { stack.delete(t); }
  }
  const schema = visit(result, 0);
  return { schema, incomplete };
}

async function main() {
  const data = [];
  for await (const bytes of process.stdin) data.push(bytes);
  const result = JSON.stringify(inspect(JSON.parse(Buffer.concat(data).toString("utf8"))));
  if (Buffer.byteLength(result) > 131072) throw Error();
  process.stdout.write(result);
}
if (process.argv[2] !== "service") main().catch(() => { process.exitCode = 1; });
