// Host checks apply to runtime expressions, not comments, strings, or erased types.
function hostRules(rules, unit, checker, start, issue) {
  const names = new Set(rules.ReservedIdentifiers);
  const properties = new Set(rules.ForbiddenProperties);
  const paths = new Set(rules.ForbiddenPaths);
  const calls = rules.DirectCalls.map(r => ({...r,parts:r.Path.split("."),seen:new Set()}));
  const local = n => checker.getSymbolAtLocation(n)?.declarations?.some(d =>
    d.getSourceFile() === unit && d.getStart(unit) >= start);
  function unwrap(n) {
    while (n && (ts.isAsExpression(n) || ts.isTypeAssertionExpression(n) ||
      ts.isParenthesizedExpression(n) || ts.isNonNullExpression(n) || ts.isSatisfiesExpression(n)))
      n = n.expression;
    return n;
  }
  return function inspect(n) {
    const p = n.parent;
    if (ts.isPropertyAccessExpression(n) || ts.isElementAccessExpression(n)) {
      const obj = unwrap(n.expression), arg = unwrap(n.argumentExpression);
      const key = n.name?.text ?? (arg && ts.isStringLiteral(arg) ? arg.text : null);
      if (properties.has(key) || (ts.isIdentifier(obj) && paths.has(obj.text+"."+key) && !local(obj)))
        issue(n,"This property is unavailable in this host.","host.property");
    }
    if (!ts.isIdentifier(n) || (p.name === n && (ts.isPropertyAccessExpression(p) ||
        ts.isPropertyAssignment(p) || ts.isMethodDeclaration(p) || ts.isPropertyDeclaration(p) ||
        ts.isAccessor(p) || ts.isTypeAliasDeclaration(p) || ts.isInterfaceDeclaration(p) ||
        ts.isTypeParameterDeclaration(p))) || (ts.isBindingElement(p) && p.propertyName === n)) return;
    if (names.has(n.text)) return issue(n,n.text+" is unavailable in this host.","host.identifier");
    if (!calls.some(r => r.parts[0] === n.text) || local(n)) return;
    const parts = [n.text];
    let access = n;
    while (ts.isPropertyAccessExpression(access.parent) && access.parent.expression === access &&
        !access.parent.questionDotToken) {
      access = access.parent;
      parts.push(access.name.text);
    }
    const call = access.parent;
    const rule = calls.find(r => r.parts.length === parts.length &&
      r.parts.every((s,i) => s === parts[i] || s === "*"));
    if (!rule || !ts.isCallExpression(call) || call.expression !== access || call.questionDotToken)
      return issue(n,"Use a direct, static call on "+n.text+".","host.direct");
    if (rule.RequireAwait && !ts.isAwaitExpression(call.parent))
      return issue(n,"Await this call directly.","host.await");
    if (rule.ArgumentCount != null && (call.arguments.length !== rule.ArgumentCount ||
        call.arguments.some(ts.isSpreadElement)))
      return issue(n,"Expected "+rule.ArgumentCount+" arguments without spreads.","host.arguments");
    if (rule.LiteralFirstArgument) {
      const key = unwrap(call.arguments[0]);
      if (!key || !ts.isStringLiteral(key))
        return issue(n,"Use a string literal for the first argument.","host.literal");
      rule.seen.add(key.text);
      if (rule.DistinctNameLimit != null && rule.seen.size > rule.DistinctNameLimit)
        issue(n,"Too many distinct names in this script.","host.limit");
    }
  };
}
