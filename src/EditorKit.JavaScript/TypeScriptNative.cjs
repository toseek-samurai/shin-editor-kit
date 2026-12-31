// The SDK supplies absolute verified paths, never a project or a system installation.
// Ordinary custom TypeScriptOutputProvider instances use their own language service.
function nativeChecker(exe, libraries, src) {
  const root = path.resolve(path.dirname(process.argv[1]), "../ts7");
  const api7 = require(path.join(root, "dist/api/sync/api.js"));
  const {createFileSystem,createFileSystemLayer} = require(path.join(root, "dist/api/fs.js"));
  const api = new api7.API({tsserverPath:exe,useCaseSensitiveFileNames:true,runExternalCode:false});
  // Use the same virtual paths as the language service. On Windows, resolving
  // the body against CWD can leave the old snapshot keyed by a different drive case.
  const roots = [src];
  const files = Object.entries(libraries).map(([name,data]) => {
    const file = "/" + name;
    roots.push(file);
    return [file,data];
  });
  // No fallback to the host filesystem, even for imports or triple-slash references.
  const lib = path.join(root,"lib");
  const bin = path.dirname(fs.realpathSync(exe));
  for (const name of fs.readdirSync(lib)) {
    if (!/^lib\.(es|decorators)[a-z0-9.]*\.d\.ts$/.test(name)) continue;
    files.push([path.join(bin,name),fs.readFileSync(path.join(lib,name),"utf8")]);
  }
  let snapshot, program, returns, previous;
  function release() {
    program?.dispose();
    snapshot?.dispose();
    program = snapshot = previous = undefined;
  }
  return function check(text, strictReturns) {
    if (returns !== strictReturns) release();
    if (text !== previous) {
      const body = [src,text];
      const next = snapshot ? snapshot.update({
        fileSystem:createFileSystemLayer([body]),ensurePrograms:[program.id]
      }) : api.createSnapshot({
        fileSystem:createFileSystem([...files,body]),
        createPrograms:[{rootFiles:roots,compilerOptions:{
          target:api7.ScriptTarget.ES2023, module:api7.ModuleKind.ESNext,
          moduleResolution:api7.ModuleResolutionKind.Bundler,lib:["lib.es2023.d.ts"],
          types:[],typeRoots:[],noResolve:true,noEmit:true,strict:true,noImplicitReturns:strictReturns,
          skipLibCheck:true,erasableSyntaxOnly:true,noUncheckedIndexedAccess:true,exactOptionalPropertyTypes:true
        }}]
      });
      const current = snapshot ? next.getProgram(program.id) : next.operation.createdPrograms[0];
      release();
      snapshot = next;
      program = current;
      if (!program || program.getGlobalDiagnostics().length || program.getProgramDiagnostics().length)
        throw Error("Invalid compiler environment");
      returns = strictReturns;
      previous = text;
    }
    // Positions are UTF-16 offsets in the exact source, independent of LSP line splitting.
    const syntax = program.getSyntacticDiagnostics(src);
    const diagnostics = syntax.length ? syntax : program.getSemanticDiagnostics(src);
    return diagnostics.map(d => ({start:d.pos,length:d.end-d.pos,code:d.code,messageText:d.text}));
  };
}
