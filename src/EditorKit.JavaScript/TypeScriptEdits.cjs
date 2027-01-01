// A body lives inside a generated function. Only its lexical declarations are
// editable; a member of an argument or OUT shape is a contract, not a local.
function editorRename(service, file, at, name, files, start, end, rules) {
  if (!name || name.length > 128 || !ts.isIdentifierText(name,ts.ScriptTarget.ES2023) ||
      ts.stringToToken(name) !== undefined || ["arguments","eval","__editorBody"].includes(name) ||
      rules?.ReservedIdentifiers?.includes(name)) return null;
  const info = service.getRenameInfo(file, at, {allowRenameOfImportPath:false});
  if (!info.canRename || info.fileToRename || info.displayName === name) return null;
  const program = service.getProgram(), unit = program.getSourceFile(file);
  if (!files) {
    const defs = service.getDefinitionAtPosition(file,at);
    if (defs?.length !== 1 || defs[0].fileName !== file || defs[0].textSpan.start < start ||
        defs[0].textSpan.start + defs[0].textSpan.length > end) return null;
    const id = ts.getTokenAtPosition(unit,defs[0].textSpan.start);
    const decl = id.parent;
    if (!ts.isIdentifier(id) || decl.name !== id || !(ts.isVariableDeclaration(decl) ||
        ts.isFunctionDeclaration(decl) || ts.isParameter(decl) || ts.isBindingElement(decl) ||
        ts.isTypeAliasDeclaration(decl) || ts.isInterfaceDeclaration(decl) || ts.isClassDeclaration(decl))) return null;
    const checker = program.getTypeChecker();
    if (checker.resolveName(name, id, ts.SymbolFlags.Value | ts.SymbolFlags.Type, false)) return null;
  }
  const refs = service.findRenameLocations(file,at,false,false,true);
  if (!refs?.length || refs.length > 2048) return null;
  const touched = new Set();
  for (const ref of refs) {
    if (files ? !files.has(ref.fileName) : ref.fileName !== file || ref.textSpan.start < start ||
        ref.textSpan.start + ref.textSpan.length > end) return null;
    touched.add(ref.fileName);
  }
  // Conservative collision check across affected scopes, including shadowing
  // at a use site. Do not match comments, strings or generated declarations.
  for (const path of touched) {
    const stack = [program.getSourceFile(path)];
    while (stack.length) {
      const node = stack.pop();
      if (!files && (node.end <= start || node.pos >= end)) continue;
      if (ts.isIdentifier(node) && node.text === name) return null;
      ts.forEachChild(node,child => { stack.push(child); });
    }
  }
  return refs.map(d => [d.fileName,d.textSpan.start - start,d.textSpan.length,
    (d.prefixText ?? "") + name + (d.suffixText ?? "")]);
}

function editorActions(service, file, at, length, start, end) {
  if (at < start || at + length > end || length > 16384) return [];
  const result = [];
  const options = {indentSize:2,tabSize:2,convertTabsToSpaces:true,insertSpaceBeforeAndAfterBinaryOperators:true,
    insertSpaceAfterCommaDelimiter:true,insertSpaceAfterKeywordsInControlFlowStatements:true,
    newLineCharacter:service.getProgram().getSourceFile(file).text.includes("\r\n") ? "\r\n" : "\n"};
  const preferences = {allowTextChangesInNewFiles:false,provideRefactorNotApplicableReason:false};
  function offer(title, proposal) {
    const changes = proposal?.edits ?? proposal?.changes;
    if (proposal?.commands?.length || changes?.length !== 1 || changes[0].fileName !== file ||
        changes[0].isNewFile || result.length >= 6) return;
    const edits = changes[0].textChanges;
    if (!edits.length || edits.length > 64 || edits.some(e => e.span.start < start ||
        e.span.start + e.span.length > end || e.newText.includes("__editorBody"))) return;
    result.push([title, edits.map(e => [e.span.start-start, e.span.length, e.newText])]);
  }
  for (const d of service.getSemanticDiagnostics(file)) {
    if (![2551,2552,2561,2820].includes(d.code) || d.start > at + length || d.start + d.length < at) continue;
    const fixes = service.getCodeFixesAtPosition(file,d.start,d.start+d.length,[d.code],options,preferences);
    for (const fix of fixes) if (fix.fixName === "spelling") offer(fix.description, fix);
    break;
  }
  if (!length) return result;
  const range = {pos:at,end:at+length};
  for (const group of service.getApplicableRefactors(file,range,preferences,"invoked")) {
    for (const action of group.actions) {
      if (action.notApplicableReason || !["refactor.extract.constant","refactor.extract.function"].includes(action.kind)) continue;
      const proposal = service.getEditsForRefactor(file,options,range,group.name,action.name,preferences);
      const title = action.description.replace("in enclosing scope","").replaceAll("__editorBody","script").trim();
      offer(title, proposal);
    }
  }
  return result;
}
