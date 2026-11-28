import { describe, expect, it } from "vitest";
import cases from "./secret-names-cases.json";
import { classifyName, isPublicBuildName } from "./envNames";

describe("the name rule that decides whether a variable is a secret", () => {
  it("agrees with the shared table, which the CLI is tested against too", () => {
    const entries = Object.entries(cases.cases);
    expect(entries.length).toBeGreaterThanOrEqual(70);
    const wrong = entries.filter(([name, secret]) => classifyName(name).secret !== secret).map(([name]) => name);
    expect(wrong).toEqual([]);
  });

  it("explains every answer in words", () => {
    expect(classifyName("STRIPE_SECRET_KEY").reason).toContain("SECRET");
    expect(classifyName("NODE_ENV").reason).toContain("well-known");
    expect(classifyName("NEXT_PUBLIC_X").reason).toContain("public build-time prefix");
    expect(classifyName("FEATURE_ENABLED").reason).toContain("non-sensitive");
    expect(classifyName("WHATEVER").reason).toContain("treated as a secret");
  });

  it("lets a credential word win over a public prefix", () => {
    expect(classifyName("NEXT_PUBLIC_API_KEY").secret).toBe(true);
    expect(classifyName("VITE_SECRET").secret).toBe(true);
  });

  it("recognises the names frameworks compile into public code", () => {
    expect(isPublicBuildName("NEXT_PUBLIC_A")).toBe(true);
    expect(isPublicBuildName("vite_b")).toBe(true);
    expect(isPublicBuildName("DATABASE_URL")).toBe(false);
  });
});
