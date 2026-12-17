import { describe, expect, it } from "vitest";
import { parseEnv } from "./deploy";
import { parseDotEnv } from "./dotenv";
import { stagePaste } from "./environment";
import cases from "./dotenv-cases.json";

describe("reading a .env file (the CLI's rules: the same table pins both)", () => {
  it.each((cases as unknown as { what: string; text: string; values: Record<string, string>; problems?: string[]; references?: string[] }[]).map((c) => [c.what, c] as const))("%s", (_what, c) => {
    const read = parseDotEnv(c.text);

    expect(read.values).toEqual(c.values);
    expect(read.problems).toEqual(c.problems ?? []);
    expect(read.references).toEqual(c.references ?? []);
  });

  it("never repeats what a broken line says", () => {
    const { problems } = parseEnv("bad line HUNTER2\n1X=HUNTER2\nA=HUNTER2\nA=HUNTER2\nB=\"HUNTER2");

    expect(problems.length).toBe(4);
    expect(problems.join()).not.toContain("HUNTER2");
  });

  it("lines up an empty value as an empty value, for a new variable and for an existing one", () => {
    const { staged, problems } = stagePaste([], [{ name: "OLD", secret: false, value: "x" }], "NEW=\nOLD=\n");

    expect(problems).toEqual([]);
    expect(staged).toEqual([{ action: "add", name: "NEW", value: "", secret: true }, { action: "update", name: "OLD", value: "", secret: false, flagChanged: false }]);
  });
});
