// Only the verified SDK and the host-supplied in-memory module list are visible to the resolver.
const ts = require(process.argv[1]);
const path = require("node:path").posix;
const options = {
  moduleResolution: ts.ModuleResolutionKind.Bundler, allowJs: true,
  jsx: ts.JsxEmit.Preserve, allowImportingTsExtensions: true
};
let settings;
const resolve = (files, file, spec) => ts.resolveModuleName(spec, file, {...options, ...settings(file)}, {
  fileExists: name => files.has(name), readFile: () => undefined, useCaseSensitiveFileNames: true
}).resolvedModule?.resolvedFileName;
const full = name => "/project/" + name;
let before, after, source, target, reverse;
const found = new Set();

function wildcard(pattern, value) {
  const [head, tail] = pattern.split("*");
  return tail !== undefined && value.startsWith(head) && value.endsWith(tail) && value.length >= head.length + tail.length
    ? value.slice(head.length, value.length - tail.length) : undefined;
}

function candidates(file, spec) {
  const base = file.slice(0, -path.extname(file).length);
  const suffix = /\.(?:[cm]?[jt]s|[jt]sx)$/.exec(spec)?.[0];
  return suffix ? [base + suffix, file] : [base.replace(/\/index$/, ""), base, file];
}

function alias(owner, spec, desired) {
  const paths = settings(owner).paths ?? {};
  // Keep the same alias family. Never silently replace a public alias with a relative path.
  const pattern = Object.hasOwn(paths, spec) ? spec : Object.keys(paths)
    .filter(key => wildcard(key, spec) !== undefined).sort((a,b) => b.indexOf("*") - a.indexOf("*"))[0];
  if (pattern?.includes("*")) {
    for (const template of paths[pattern]) {
      for (const name of candidates(desired, spec)) {
        const part = wildcard(template, name);
        if (!part || part.split("/").includes("..")) continue;
        const candidate = pattern.replace("*", () => part);
        if (resolve(after, owner, candidate) === desired) return candidate;
      }
    }
  }
  throw Error("Alias must be updated separately");
}

function replacement(owner, spec) {
  const isRelative = spec.startsWith("./") || spec.startsWith("../");
  if (!isRelative && (spec.startsWith("/") || !settings(owner).paths && !settings(owner === source ? target : owner).paths))
    return spec;
  const existing = resolve(before, owner, spec);
  const nextOwner = owner === source ? target : owner;
  const desired = existing === source ? target : existing;
  const actual = resolve(after, nextOwner, spec);
  if (isRelative && !existing && owner === source && path.dirname(owner) !== path.dirname(nextOwner))
    throw Error("Cannot move an unresolved dependency");
  if (actual === desired) return spec;
  if (!desired || !before.has(existing)) throw Error("Resolution would change");
  if (!isRelative) return alias(nextOwner, spec, desired);

  let relative = path.relative(path.dirname(nextOwner), desired);
  if (!relative.startsWith("../")) relative = "./" + relative;
  for (const candidate of candidates(relative, spec))
    if (resolve(after, nextOwner, candidate) === desired) return candidate;
  throw Error("Ambiguous module target");
}

function inspect([name, text]) {
  const file = full(name);
  settings(file);
  const tree = ts.createSourceFile(file, text, ts.ScriptTarget.Latest, false);
  const edits = [];
  function visit(node) {
    let ref;
    if (ts.isImportDeclaration(node) || ts.isExportDeclaration(node)) ref = node.moduleSpecifier;
    else if (ts.isExternalModuleReference(node)) ref = node.expression;
    else if (ts.isImportTypeNode(node) && ts.isLiteralTypeNode(node.argument)) ref = node.argument.literal;
    else if (ts.isCallExpression(node) && (node.expression.kind === ts.SyntaxKind.ImportKeyword ||
              ts.isIdentifier(node.expression) && node.expression.text === "require")) ref = node.arguments[0];
    if (ref && ts.isStringLiteralLike(ref) && !target) {
      const dependency = resolve(before, file, ref.text);
      const match = reverse ? dependency === source && file : dependency;
      if (match && before.has(match) && !found.has(match)) {
        found.add(match);
        const start = ref.getStart(tree) + 1;
        const { line, character } = tree.getLineAndCharacterOfPosition(start);
        edits.push([match.slice(full("").length), start, ref.end - start - 1, line, character]);
      }
    } else if (ref && ts.isStringLiteralLike(ref)) {
      const spec = ref.text, change = replacement(file, spec);
      if (change !== spec) {
        const start = ref.getStart(tree) + 1;
        if (text.slice(start, ref.end - 1) !== spec || /['"\x60\\\r\n$]/.test(change))
          throw Error("Escaped path is not supported");
        edits.push([name, start, spec, change]);
      }
    }
    ts.forEachChild(node, visit);
  }
  visit(tree);
  return edits;
}

require("node:readline").createInterface({ input: process.stdin }).on("line", line => {
  try {
    const input = JSON.parse(line);
    if (!before) {
      settings = moduleSettings(input.configs);
      source = full(input.source);
      target = input.target && full(input.target);
      reverse = input.reverse;
      before = new Set(input.paths.map(full));
      if (target) {
        settings(target);
        after = new Set(before);
        after.delete(source);
        after.add(target);
      }
      console.log("true");
    } else console.log(JSON.stringify(Object.entries(input).flatMap(inspect)));
  } catch { console.log("null"); }
});
