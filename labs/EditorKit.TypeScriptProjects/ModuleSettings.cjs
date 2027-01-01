// Keep both SDKs and the rename planner inside the same host-supplied virtual root.
function moduleSettings(configs, compiler = false) {
  const posix = require("node:path").posix;
  const root = "/project";
  const files = new Map(Object.entries(configs).map(([name, text]) => [root + "/" + name, text]));
  const cache = new Map();
  const host = {
    useCaseSensitiveFileNames: true, getCurrentDirectory: () => root,
    fileExists: name => files.has(name),
    readFile(name) {
      const text = files.get(name);
      if (text !== undefined && ts.parseConfigFileTextToJson(name, text).error) throw Error("Invalid JSONC");
      return text;
    },
    readDirectory: () => [], onUnRecoverableConfigFileDiagnostic: () => { throw Error("Invalid tsconfig"); }
  };

  function parse(name) {
    // The SDK handles JSONC, relative extends and the origin of inherited paths.
    // Do not forward plugins, references, output settings or type roots.
    const config = ts.getParsedCommandLineOfConfigFile(name, {}, host);
    if (!config || config.errors.some(e => e.code !== 18002 && e.code !== 18003))
      throw Error("Unsupported tsconfig");
    const { paths, baseUrl, pathsBasePath } = config.options;
    const base = baseUrl ?? pathsBasePath ?? posix.dirname(name);
    const local = value => {
      const resolved = posix.resolve(base, value);
      if (resolved !== root && !resolved.startsWith(root + "/")) throw Error("Outside project");
      return resolved;
    };
    const mappings = Object.create(null);
    for (const [pattern, targets] of Object.entries(paths ?? {})) {
      if (!pattern || pattern.split("*").length > 2 || !Array.isArray(targets) || !targets.length ||
          targets.some(value => typeof value !== "string" || value.split("*").length > 2))
        throw Error("Invalid path mapping");
      mappings[pattern] = targets.map(local);
    }
    // Represent legacy bare imports as a last choice, without turning on baseUrl in TS 7.
    if (baseUrl) (mappings["*"] ??= []).push(local("*"));
    const settings = Object.keys(mappings).length ? { paths: mappings, pathsBasePath: root } : {};
    if (compiler) {
      // Never copy arbitrary compiler options: the hosts own I/O, plugins and emit.
      for (const flag of ["strict", "strictNullChecks", "noImplicitAny", "noUncheckedIndexedAccess",
          "exactOptionalPropertyTypes", "noImplicitReturns", "noUnusedLocals", "noUnusedParameters", "checkJs"]) {
        if (typeof config.options[flag] === "boolean") settings[flag] = config.options[flag];
      }
    }
    return settings;
  }

  return file => {
    let dir = posix.dirname(file);
    while (dir === root || dir.startsWith(root + "/")) {
      const name = dir + "/tsconfig.json";
      if (files.has(name)) {
        if (!cache.has(name)) cache.set(name, parse(name));
        return cache.get(name);
      }
      dir = posix.dirname(dir);
    }
    return {};
  };
}
