// Local projects do not load installed packages. Keep notices in Problems, but
// do not decorate every JSX line for a dependency the catalog cannot supply.
function catalogDiagnostics(unit, issues, compiler) {
  const missing = new Set();
  const aliases = Object.keys(compiler.paths ?? {}).filter(name => name !== "*");
  const mapped = name => aliases.some(pattern => {
    const [prefix,suffix] = pattern.split("*");
    return suffix === undefined ? name === prefix : name.startsWith(prefix) && name.endsWith(suffix);
  });
  const advisory = new Set();
  for (const issue of issues) {
    if (![2307,2882,7016].includes(issue.code)) continue;
    const token = ts.getTokenAtPosition(unit,issue.pos);
    if (!ts.isStringLiteralLike(token)) continue;
    const name = token.text;
    if ((name.startsWith(".") || name.startsWith("/") || mapped(name)) &&
        !/\.(?:css|scss|svg|png|jpg|webp)$/.test(name)) continue;
    missing.add(name);
    advisory.add(issue);
  }

  function lacksContext(token) {
    const attribute = ts.findAncestor(token, ts.isJsxAttribute);
    if (!attribute) return false;
    const tag = attribute.parent.parent.tagName;
    if (!tag || !ts.isIdentifier(tag)) return false;
    const declarations = service.getProgram().getTypeChecker().getSymbolAtLocation(tag)?.declarations ?? [];
    return declarations.some(node => {
      const origin = ts.findAncestor(node, ts.isImportDeclaration);
      return origin && missing.has(origin.moduleSpecifier.text);
    });
  }

  const errors = [], notices = [];
  for (const issue of issues) {
    const {pos,end,code,text} = issue;
    const notice = advisory.has(issue) || code === 7026 ||
      (missing.size && (code === 7006 || code === 7031) && lacksContext(ts.getTokenAtPosition(unit,pos)));
    // Avoid underlining an entire multi-line element for a single diagnostic.
    const newline = unit.text.indexOf("\n",pos);
    const length = newline >= pos && newline < end ? unit.text.slice(pos,newline).trimEnd().length : end-pos;
    const row = [pos,length,code,(notice ? "Local types incomplete: " : "") + text.slice(0,600),!!notice];
    (notice ? notices : errors).push(row);
    if (errors.length === 128) break;
  }
  return [...errors,...notices].slice(0,128).sort((a,b)=>a[0]-b[0]);
}
