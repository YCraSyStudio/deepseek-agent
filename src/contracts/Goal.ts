/** Only a command in the current submitted message can opt into Goal mode. */
export function parseGoal(text: string) {
  const request = text.trim();
  if (!/^\/goal(?:\s|$)/.test(request)) {
    return undefined;
  }
  const divider = request.search(/[ \t]::[ \t]/);
  if (divider < 0 || /[\r\n\0]/.test(request)) {
    return null;
  }
  const objective = request.slice(5, divider).trim();
  const command = request.slice(divider + 4).trim();
  return objective && command ? { objective, command } : null;
}
