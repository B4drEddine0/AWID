// Lists what the public legal pages still need from the operator (src/site/legal.ts). Exit code 1 while anything is missing, 0 when the pages can be published as final.
// Run it before the production rollout: npm run check:legal (Node 24: it reads the TypeScript file directly).
import { legalDetails, missingFor, missingLegalDetails, operatorFieldLabels, requiredByPage } from "../src/site/legal.ts";

const missing = missingLegalDetails(legalDetails);
if (missing.length === 0) {
  console.log("The legal and contact pages have every operator detail they need.");
  process.exit(0);
}
console.log(`The legal and contact pages are NOT final: ${missing.length} operator detail(s) missing (src/site/legal.ts).\n`);
for (const field of missing) {
  const pages = Object.keys(requiredByPage).filter((page) => missingFor(page, legalDetails).includes(field));
  console.log(`  - ${field}: ${operatorFieldLabels[field]}  [needed by: ${pages.join(", ")}]`);
}
console.log("\nNothing is guessed: until a detail is supplied, the sections that depend on it are not shown and each page says it is not final.");
process.exit(1);
