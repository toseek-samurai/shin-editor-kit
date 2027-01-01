// One isolated virtual project per worker. Only the verified SDK libraries use fs.
const fs = require("node:fs");
const path = require("node:path");
const ts = require(process.argv[1]);
const root = path.resolve(path.dirname(process.argv[1]), "../ts7");
const exe = process.argv[2];
const api7 = require(path.join(root, "dist/api/sync/api.js"));
const {createFileSystem, createFileSystemLayer} = require(path.join(root, "dist/api/fs.js"));
const api = new api7.API({tsserverPath:exe, useCaseSensitiveFileNames:true, runExternalCode:false});
const sources = new Map();
const declarations = new Map();
const nativeLibs = [];
for (const name of fs.readdirSync(path.join(root, "lib"))) {
  if (/^lib\.(es|decorators)[a-z0-9.]*\.d\.ts$/.test(name))
    nativeLibs.push([path.join(path.dirname(fs.realpathSync(exe)),name),
      fs.readFileSync(path.join(root,"lib",name),"utf8")]);
}
for (const name of fs.readdirSync(path.dirname(process.argv[1]))) {
  if (/^lib\.(es|decorators)[a-z0-9.]*\.d\.ts$/.test(name))
    declarations.set("/lib/"+name, fs.readFileSync(path.join(path.dirname(process.argv[1]),name),"utf8"));
}
const shared = {
  types:[], typeRoots:[], noEmit:true, strict:true, skipLibCheck:true,
  noUncheckedIndexedAccess:true, exactOptionalPropertyTypes:true, allowImportingTsExtensions:true
};
let diskCatalog = false;
let focus, nativeEntry, wholeProject = false;
let ambient = [];
// Both compilers resolve imports from the full virtual file map. Only a global
// query needs all scripts as roots; editing uses the active dependency closure.
const roots = file => diskCatalog && file ? [...new Set([file,...ambient])] : [...sources.keys()];
const options = {...shared, module:ts.ModuleKind.ESNext, target:ts.ScriptTarget.ES2023,
  moduleDetection:ts.ModuleDetectionKind.Force, moduleResolution:ts.ModuleResolutionKind.Bundler,
  lib:["lib.es2023.d.ts"]};
const read = name => sources.get(name)?.text ?? declarations.get(name);
const host = {
  getCompilationSettings:()=>options, getCurrentDirectory:()=>"/project",
  getScriptFileNames:()=>roots(wholeProject ? null : focus), getScriptVersion:name=>String(sources.get(name)?.version ?? 0),
  getDefaultLibFileName:()=>"/lib/lib.es2023.d.ts", getDefaultLibLocation:()=>"/lib",
  useCaseSensitiveFileNames:()=>true, fileExists:name=>read(name)!==undefined,
  readFile:read, getDirectories:()=>[],
  getScriptSnapshot(name) {
    const text = read(name);
    return text === undefined ? undefined : ts.ScriptSnapshot.fromString(text);
  }
};
let service, snapshot, program, serial = 0, nativeVersion = -1, topology = false;
const dirty = new Set();
let staging;
function sync(files, reset) {
  if (reset) {
    for (const name of sources.keys()) {
      if (!Object.hasOwn(files,name)) { sources.delete(name); topology = true; }
    }
  }
  for (const [name,text] of Object.entries(files)) {
    if (!sources.has(name)) topology = true;
    if (sources.get(name)?.text === text) continue;
    sources.set(name, {text,version:++serial});
    dirty.add(name);
  }
  if (topology || !service) {
    ambient = [...sources.keys()].filter(name => /\.d\.[cm]?ts$/.test(name));
    wholeProject = false;
    focus = undefined;
    dirty.clear();
    service?.dispose();
    service = ts.createLanguageService(host);
    program?.dispose();
    snapshot?.dispose();
    program = snapshot = undefined;
    topology = false;
  }
}
function native(file) {
  if (diskCatalog && nativeEntry !== file) {
    program?.dispose();
    snapshot?.dispose();
    program = snapshot = undefined;
    nativeEntry = file;
  }
  if (!program || nativeVersion !== serial) {
    const entries = names => [...names].map(n=>[n,read(n)]);
    const next = snapshot ? snapshot.update({
      fileSystem:createFileSystemLayer(entries(dirty)),ensurePrograms:[program.id]
    }) : api.createSnapshot({
      fileSystem:createFileSystem([...nativeLibs,...entries(sources.keys())]),
      createPrograms:[{rootFiles:roots(file),compilerOptions:{
        ...shared, lib:["lib.es2023.d.ts"], target:api7.ScriptTarget.ES2023, module:api7.ModuleKind.ESNext,
        moduleResolution:api7.ModuleResolutionKind.Bundler, moduleDetection:api7.ModuleDetectionKind.Force,
        erasableSyntaxOnly:true
      }}]
    });
    const updated = snapshot ? next.getProgram(program.id) : next.operation.createdPrograms[0];
    program?.dispose();
    snapshot?.dispose();
    program = updated;
    snapshot = next;
    if (!program || program.getGlobalDiagnostics().length || program.getProgramDiagnostics().length)
      throw Error("Invalid compiler environment");
    nativeVersion = serial;
    dirty.clear();
  }
  const syntax = program.getSyntacticDiagnostics(file);
  const issues = syntax.length ? syntax : program.getSemanticDiagnostics(file);
  if (!diskCatalog || syntax.length)
    return issues.slice(0,128).map(d=>[d.pos,d.end-d.pos,d.code,d.text.slice(0,600),false]);
  return catalogDiagnostics(service.getProgram().getSourceFile(file),issues,options);
}
function imports() {
  const result = [];
  for (const [name] of sources) {
    const unit = service.getProgram().getSourceFile(name);
    for (const ref of unit.imports ?? []) {
      const target = ts.resolveModuleName(ref.text,name,options,host).resolvedModule?.resolvedFileName;
      result.push([name,sources.has(target) ? target : null,ref.getStart(unit)+1,ref.getWidth(unit)-2,ref.text]);
      if (result.length > 2048) throw Error("Too many imports");
    }
  }
  return result;
}
const kinds = {identifier:8,keyword:3,string:1,number:2,comment:4,"class name":6,"interface name":6,"type alias name":6};
function handle({op,files,file,at,newName,length,configs,entry,reset}) {
  if (op === "init") {
    const mapping = moduleSettings(configs, !!entry)(entry ?? "/project/entry.ts");
    if (entry) {
      diskCatalog = true;
      Object.assign(shared, {allowJs:true, jsx:api7.JsxEmit.Preserve,
        noUncheckedIndexedAccess:false, exactOptionalPropertyTypes:false});
      Object.assign(options, shared, {jsx:ts.JsxEmit.Preserve});
    }
    Object.assign(options, mapping);
    Object.assign(shared, mapping);
    return true;
  }
  if (op === "stage") {
    staging ??= Object.create(null);
    Object.assign(staging,files);
    return true;
  }
  if (staging || reset) {
    const incoming = staging ?? {};
    staging = undefined;
    sync(incoming, reset);
  }
  if (op === "ready") return true;
  if (diskCatalog) {
    if (file && file !== focus) {
      focus = file;
      wholeProject = false;
    }
    if (["imports","symbols","navigate","references","rename"].includes(op)) wholeProject = true;
  }
  if (op === "imports") return imports();
  if (op === "symbols") {
    const rows = [];
    for (const [path, doc] of sources) {
      rows.push(...editorSymbols(service, path, 0, doc.text.length, 4096 - rows.length));
      if (rows.length >= 4096) break;
    }
    return rows;
  }
  const text = read(file);
  if (!sources.has(file)) return null;
  if (op === "outline") return editorSymbols(service, file, 0, text.length, 512);
  if (op === "documentation") return editorDocumentation(service, file, 0, text.length, at);
  if (op === "hints") return editorHints(service, file, 0, text.length);
  if (op === "analyze") {
    const tokens = [];
    let tips = 0;
    for (const {textSpan:s,classificationType:c} of service.getSyntacticClassifications(file,{start:0,length:text.length})) {
      let kind = kinds[c], tip = null;
      if (kind === undefined) continue;
      if (kind === 8 && ++tips <= 100) {
        const info = service.getQuickInfoAtPosition(file,s.start);
        if (info) {
          tip = ts.displayPartsToString(info.displayParts).slice(0,240);
          if (["function","method"].includes(info.kind)) kind = 5;
          else if (["type","interface","class"].includes(info.kind)) kind = 6;
          else if (info.kind === "property") kind = 0;
        }
      }
      tokens.push([s.start,s.length,kind,tip]);
    }
    return {tokens,diagnostics:native(file)};
  }
  if (op === "completion") {
    const info = service.getCompletionsAtPosition(file,at,{includeCompletionsForModuleExports:false});
    const prefix = /[\p{L}\p{N}_$]*$/u.exec(text.slice(0,at))[0];
    const tail = /^[\p{L}\p{N}_$]*/u.exec(text.slice(at))[0];
    return (info?.entries ?? []).filter(e=>!e.source && e.name.toLowerCase().startsWith(prefix.toLowerCase()))
      .slice(0,160).map(e=>{
        const span = e.replacementSpan ?? info.optionalReplacementSpan;
        return [e.name,span?.start ?? at-prefix.length,span?.length ?? prefix.length+tail.length,e.kind];
      });
  }
  const location = d => [d.fileName,d.textSpan.start,d.textSpan.length];
  if (op === "signature") {
    const help = service.getSignatureHelpItems(file,at,undefined);
    if (!help?.items.length) return null;
    const item = help.items[help.selectedItemIndex];
    const display = ts.displayPartsToString;
    const parts = item.parameters.map(p=>display(p.displayParts));
    const prefix = display(item.prefixDisplayParts), sep = display(item.separatorDisplayParts);
    const index = help.argumentIndex;
    return [prefix + parts.join(sep) + display(item.suffixDisplayParts),
      index < parts.length ? prefix.length + parts.slice(0,index).reduce((n,p)=>n+p.length+sep.length,0) : 0,
      parts[index]?.length ?? 0];
  }
  if (op === "navigate" || op === "definition" || op === "references") {
    const defs = op === "references" ? [] : service.getDefinitionAtPosition(file,at)?.filter(d=>sources.has(d.fileName)) ?? [];
    const refs = op === "definition" ? [] : service.getReferencesAtPosition(file,at)?.filter(d=>sources.has(d.fileName)) ?? [];
    return {definition:defs.length===1 ? location(defs[0]) : null,references:refs.slice(0,2048).map(location)};
  }
  if (op === "rename") return editorRename(service,file,at,newName,sources,0,text.length);
  if (op === "actions") return editorActions(service,file,at,length,0,text.length);
  return null;
}
(async()=>{
  for await (const line of require("node:readline").createInterface({input:process.stdin,crlfDelay:Infinity})) {
    try {
      const result = JSON.stringify(handle(JSON.parse(line)));
      process.stdout.write((Buffer.byteLength(result)<=1048576 ? result : "null")+"\n");
    } catch { process.stdout.write("null\n"); }
  }
})();
