// Both service programs work in UTF-16. Never return offsets in the generated wrapper.
function editorSymbols(service, file, start, length, limit) {
  const rows = [];
  const todo = [...(service.getNavigationTree(file).childItems ?? [])];
  while (todo.length && rows.length < limit) {
    const item = todo.pop();
    const range = item.nameSpan;
    if (range && range.start >= start && range.start + range.length <= start + length &&
        item.kind !== "alias" && item.text.length <= 160) {
      const extent = item.spans.find(s => s.start >= start && s.start + s.length <= start + length &&
        s.start <= range.start && s.start + s.length >= range.start + range.length) ?? range;
      rows.push([file, item.text, item.kind, range.start - start, range.length, extent.start - start, extent.length]);
    }
    for (const child of item.childItems ?? []) todo.push(child);
  }
  return rows.sort((a,b) => a[3] - b[3]);
}

function editorDocumentation(service, file, start, length, at) {
  if (at < start || at > start + length) return null;
  const info = service.getQuickInfoAtPosition(file, at);
  if (!info || info.textSpan.start < start || info.textSpan.start + info.textSpan.length > start + length) return null;
  const signature = ts.displayPartsToString(info.displayParts);
  if (signature.includes("__editorBody")) return null;
  const details = ts.displayPartsToString(info.documentation);
  return [info.textSpan.start - start, info.textSpan.length, signature.slice(0, 640), details.slice(0, 2048)];
}

function editorHints(service, file, start, length) {
  if (!length || length > 64000) return [];
  const hints = service.provideInlayHints(file, { start, length }, {
    includeInlayParameterNameHints: "literals",
    includeInlayParameterNameHintsWhenArgumentMatchesName: false,
    includeInlayVariableTypeHints: true,
    includeInlayVariableTypeHintsWhenTypeMatchesName: false,
    includeInlayFunctionLikeReturnTypeHints: true
  });
  const result = [];
  for (const h of hints) {
    if (h.position < start || h.position > start + length || !h.text ||
        h.text.length > 44 || /[\r\n\t]|__editorBody|^: (any|unknown|never|void)$/.test(h.text)) continue;
    result.push([h.position - start, h.text + (h.whitespaceAfter ? " " : "")]);
    if (result.length === 256) break;
  }
  return result;
}
