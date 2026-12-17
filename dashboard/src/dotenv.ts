// Reads the text of a .env file the way the common loaders do, so that a variable has the value here that it has on the developer's machine. The SAME rules as the CLI
// (Awid.Cli.Deploy.Env.DotEnvFile); both are pinned to src/dotenv-cases.json by tests on each side. Problems name the line, never its text: a line holds a secret.

const namePattern = /^[A-Za-z_][A-Za-z0-9_]{0,254}$/;
const referencePattern = /\$(\{[A-Za-z_]|[A-Za-z_])/;

export interface DotEnv {
  values: Record<string, string>;
  problems: string[];
  /** Names whose value refers to another variable (`${OTHER}`): the app receives it as it is written. */
  references: string[];
}

export function parseDotEnv(source: string): DotEnv {
  const text = source.replace(/\r\n?/g, "\n").replace(/^﻿+/, "");
  const values = new Map<string, string>();
  const firstLine = new Map<string, number>();
  const problems: string[] = [];
  const references: string[] = [];
  const endOfLine = (from: number) => { const i = text.indexOf("\n", from); return i < 0 ? text.length : i; };

  for (let at = 0, number = 0; at < text.length;) {
    number++;
    const start = at;
    let end = endOfLine(at);
    const line = text.slice(start, end);
    at = end + 1;
    if (line.trim() === "" || line.trim().startsWith("#")) continue;

    const eq = line.indexOf("=");
    const name = (eq < 0 ? "" : line.slice(0, eq)).trim().replace(/^export[ \t]+/, "");
    if (!name) { problems.push(`line ${number}: expected NAME=value.`); continue; }
    if (!namePattern.test(name)) {
      problems.push(`line ${number}: the name is not valid (letters, digits and '_', not starting with a digit).`
        + (name.includes(":") ? " Write '__' instead of ':' (ASP.NET Core reads it the same)." : name.includes(".") ? " Write '_' instead of '.', in capitals (Spring Boot reads it the same)." : ""));
      continue;
    }

    const first = number;
    const rest = line.slice(eq + 1);
    const open = eq + 1 + rest.length - rest.trimStart().length;
    const quote = /["'`]/.test(line[open] ?? "") ? line[open] : "";
    let value: string;
    if (quote) {
      const read = quoted(text, start + open);
      if (!read) { problems.push(`line ${number}: the quote is not closed.`); continue; }
      end = endOfLine(read.after);
      number += text.slice(start, end).split("\n").length - 1;
      at = end + 1;
      const tail = text.slice(read.after, end).trim();
      if (tail && !tail.startsWith("#")) { problems.push(`line ${first}: unexpected text after the closing quote.`); continue; }
      value = read.value;
    } else {
      const comment = /\s#/.exec(rest);
      value = (comment ? rest.slice(0, comment.index) : rest).trim();
    }

    if (values.has(name)) { problems.push(`line ${first}: '${name}' is already set on line ${firstLine.get(name)}.`); continue; }
    values.set(name, value);
    firstLine.set(name, first);
    if ((quote === "" || quote === '"') && referencePattern.test(value)) references.push(name);
  }
  return { values: Object.fromEntries(values), problems, references };
}

function quoted(text: string, open: number): { value: string; after: number } | null {
  const quote = text[open];
  if (quote !== '"') {
    const close = text.indexOf(quote, open + 1);
    return close < 0 ? null : { value: text.slice(open + 1, close), after: close + 1 };
  }
  let value = "";
  for (let i = open + 1; i < text.length; i++) {
    if (text[i] === '"') return { value, after: i + 1 };
    if (text[i] !== "\\" || i + 1 === text.length) { value += text[i]; continue; }
    const next = text[++i];
    value += next === "n" ? "\n" : next === "r" ? "\r" : next === "t" ? "\t" : next === '"' || next === "\\" || next === "$" ? next : `\\${next}`;
  }
  return null;
}
