import { describe, expect, it } from "vitest";
import type { EnvironmentVariable } from "./api";
import {
  buildChange, buildTimeNames, describeStaged, MAX_VALUE_LENGTH, MAX_VARIABLES, restartImpact, stageEdit, stagePaste, stageRemoval, unstage, validateValue, validateVariableName, variableCountAfter,
  type StagedChange,
} from "./environment";

const existing: EnvironmentVariable[] = [
  { name: "DATABASE_URL", secret: true },
  { name: "LOG_LEVEL", secret: false, value: "info" },
];

describe("variable names and values", () => {
  it.each(["A", "_x", "DATABASE_URL", "a1_b2", "X".repeat(255)])("accepts the name %s", (name) => expect(validateVariableName(name)).toBeNull());
  it.each(["", "1A", "A-B", "A B", "A=B", "ä", "X".repeat(256)])("refuses the name %j", (name) => expect(validateVariableName(name)).not.toBeNull());
  it("refuses a NUL and an oversized value, and accepts an empty one", () => {
    expect(validateValue("a\u0000b")).toMatch(/NUL/);
    expect(validateValue("x".repeat(MAX_VALUE_LENGTH + 1))).toMatch(/at most/);
    expect(validateValue("")).toBeNull();
    expect(validateValue("x".repeat(MAX_VALUE_LENGTH))).toBeNull();
  });
});

describe("lining up a change", () => {
  it("adds a new variable, which needs a value", () => {
    expect(stageEdit([], existing, { name: "NEW", value: "", secret: true }).error).toMatch(/Enter a value/);
    const ok = stageEdit([], existing, { name: "NEW", value: "v", secret: true });
    expect(ok.error).toBeUndefined();
    expect(ok.staged).toEqual([{ action: "add", name: "NEW", value: "v", secret: true }]);
  });

  it("changes the value of an existing variable and says whether its flag changed", () => {
    expect(stageEdit([], existing, { name: "LOG_LEVEL", value: "debug", secret: false }).staged).toEqual([{ action: "update", name: "LOG_LEVEL", value: "debug", secret: false, flagChanged: false }]);
    expect(stageEdit([], existing, { name: "LOG_LEVEL", value: "debug", secret: true }).staged).toEqual([{ action: "update", name: "LOG_LEVEL", value: "debug", secret: true, flagChanged: true }]);
  });

  it("makes a plain variable secret without asking for its value", () => {
    expect(stageEdit([], existing, { name: "LOG_LEVEL", value: "", secret: true }).staged).toEqual([{ action: "make-secret", name: "LOG_LEVEL" }]);
  });

  it("never makes a secret visible by a switch: its value must be entered again", () => {
    const refused = stageEdit([], existing, { name: "DATABASE_URL", value: "", secret: false });
    expect(refused.error).toMatch(/enter its value again/);
    expect(refused.staged).toEqual([]);
    expect(stageEdit([], existing, { name: "DATABASE_URL", value: "postgres://new", secret: false }).staged[0]).toMatchObject({ action: "update", flagChanged: true, secret: false });
  });

  it("says when there is nothing to change", () => {
    expect(stageEdit([], existing, { name: "LOG_LEVEL", value: "", secret: false }).error).toMatch(/Nothing to change/);
  });

  it("replaces an earlier change of the same variable instead of stacking them", () => {
    const first = stageEdit([], existing, { name: "LOG_LEVEL", value: "debug", secret: false }).staged;
    const second = stageEdit(first, existing, { name: "LOG_LEVEL", value: "warn", secret: false }).staged;
    expect(second).toHaveLength(1);
    expect(second[0]).toMatchObject({ value: "warn" });
  });

  it("keeps the rest when one change is refused", () => {
    const staged: StagedChange[] = [{ action: "remove", name: "DATABASE_URL" }];
    const result = stageEdit(staged, existing, { name: "1BAD", value: "x", secret: true });
    expect(result.error).toBeTruthy();
    expect(result.staged).toEqual(staged);
  });

  it("refuses to go past the platform's limit", () => {
    const many: EnvironmentVariable[] = Array.from({ length: MAX_VARIABLES }, (_, i) => ({ name: `V${i}`, secret: true }));
    expect(stageEdit([], many, { name: "ONE_TOO_MANY", value: "x", secret: true }).error).toMatch(/At most 128/);
    expect(stageEdit(stageRemoval([], "V0"), many, { name: "ONE_MORE", value: "x", secret: true }).error).toBeUndefined();
  });

  it("removes, and takes a change back", () => {
    const removed = stageRemoval([], "DATABASE_URL");
    expect(removed).toEqual([{ action: "remove", name: "DATABASE_URL" }]);
    expect(unstage(removed, "DATABASE_URL")).toEqual([]);
    const edited = stageEdit(removed, existing, { name: "DATABASE_URL", value: "v", secret: true }).staged;
    expect(edited).toEqual([{ action: "update", name: "DATABASE_URL", value: "v", secret: true, flagChanged: false }]);   // editing after removing replaces the removal
  });
});

describe("pasting several variables", () => {
  it("lines up each, secret unless its name says otherwise, like the CLI", () => {
    const { staged, problems } = stagePaste([], existing, "# comment\nSTRIPE_KEY=abc\nNODE_ENV=production\n\nNEXT_PUBLIC_SITE=https://x");
    expect(problems).toEqual([]);
    expect(staged.map((c) => [c.name, c.action === "add" ? c.secret : null])).toEqual([["STRIPE_KEY", true], ["NODE_ENV", false], ["NEXT_PUBLIC_SITE", false]]);
  });

  it("keeps the flag an existing variable already has", () => {
    const { staged } = stagePaste([], existing, "LOG_LEVEL=debug\nDATABASE_URL=postgres://x");
    expect(staged).toEqual([
      { action: "update", name: "LOG_LEVEL", value: "debug", secret: false, flagChanged: false },
      { action: "update", name: "DATABASE_URL", value: "postgres://x", secret: true, flagChanged: false },
    ]);
  });

  it("names the broken lines and never repeats their text, which may be a secret", () => {
    const { problems } = stagePaste([], existing, "GOOD=1\nthis has MY-SECRET-TEXT and no equals\n1BAD=MY-SECRET-TEXT\nGOOD=2");
    expect(problems.join(" ")).toMatch(/Line 2/);
    expect(problems.join(" ")).toMatch(/Line 3/);
    expect(problems.join(" ")).toMatch(/Line 4/);
    expect(problems.join(" ")).not.toContain("MY-SECRET-TEXT");
  });

  it("says when there is nothing in the box", () => {
    expect(stagePaste([], existing, "  \n# only a comment\n").problems).toEqual(["Nothing to add: paste KEY=VALUE lines."]);
  });
});

describe("the request", () => {
  it("is ONE request for everything lined up, omitting the flag an existing variable keeps", () => {
    const staged: StagedChange[] = [
      { action: "add", name: "NEW", value: "1", secret: true },
      { action: "update", name: "LOG_LEVEL", value: "debug", secret: false, flagChanged: false },
      { action: "update", name: "OTHER", value: "x", secret: false, flagChanged: true },
      { action: "make-secret", name: "PLAINISH" },
      { action: "remove", name: "OLD" },
    ];
    expect(buildChange(staged)).toEqual({
      set: [{ name: "NEW", value: "1", secret: true }, { name: "LOG_LEVEL", value: "debug" }, { name: "OTHER", value: "x", secret: false }, { name: "PLAINISH", secret: true }],
      remove: ["OLD"],
    });
  });

  it("leaves out what is empty", () => {
    expect(buildChange([{ action: "remove", name: "A" }])).toEqual({ remove: ["A"] });
    expect(buildChange([{ action: "add", name: "A", value: "1", secret: false }])).toEqual({ set: [{ name: "A", value: "1", secret: false }] });
  });
});

describe("what the review says", () => {
  it("describes every change without a value", () => {
    const staged: StagedChange[] = [
      { action: "add", name: "A", value: "VALUE-ONE", secret: true },
      { action: "update", name: "B", value: "VALUE-TWO", secret: false, flagChanged: true },
      { action: "make-secret", name: "C" },
      { action: "remove", name: "D" },
    ];
    const text = staged.map(describeStaged).join("\n");
    expect(text).toContain("Add A (secret)");
    expect(text).toContain("Change B and make it plain");
    expect(text).toContain("Make C secret");
    expect(text).toContain("Remove D");
    expect(text).not.toContain("VALUE-");
  });

  it("names the build-time variables, which the browser does not get from here", () => {
    expect(buildTimeNames([{ action: "add", name: "NEXT_PUBLIC_API", value: "x", secret: false }, { action: "add", name: "VITE_A", value: "x", secret: false }, { action: "add", name: "DB", value: "x", secret: true }, { action: "remove", name: "NEXT_PUBLIC_OLD" }]))
      .toEqual(["NEXT_PUBLIC_API", "VITE_A"]);
  });

  it("states the restart impact once, whatever the number of changes", () => {
    const one = restartImpact("my-app", 1);
    const many = restartImpact("my-app", 7);
    for (const text of [one, many]) {
      expect(text).toContain("restarts \"my-app\" ONCE");
      expect(text).toContain("45 seconds");
      expect(text).toContain("restored automatically");
    }
    expect(one).toContain("this change");
    expect(many).toContain("these 7 changes");
  });

  it("counts the variables after saving", () => {
    expect(variableCountAfter(existing, [{ action: "add", name: "N", value: "x", secret: true }, { action: "remove", name: "LOG_LEVEL" }])).toBe(2);
  });
});
