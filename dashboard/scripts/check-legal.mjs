// Lists what the public legal pages still need from the operator (src/site/legal.ts). Exit code 1 while anything is missing, 0 when the pages can be published as final.
// Run it before the production rollout: npm run check:legal (Node 24: it reads the TypeScript file directly).
import { legalDetails, missingFor, missingLegalDetails, operatorFieldLabels, pendingConfirmations, requiredByPage } from "../src/site/legal.ts";

const missing = missingLegalDetails(legalDetails);
if (missing.length === 0 && legalDetails.legalWordingConfirmed) {
  console.log("The legal and contact pages have every operator detail they need, and their legal wording is confirmed.");
  process.exit(0);
}
console.log("The legal and contact pages are NOT final (src/site/legal.ts).\n");
if (missing.length > 0) {
  console.log(`${missing.length} operator detail(s) missing:`);
  for (const field of missing) {
    const pages = Object.keys(requiredByPage).filter((page) => missingFor(page, legalDetails).includes(field));
    console.log(`  - ${field}: ${operatorFieldLabels[field]}  [needed by: ${pages.join(", ")}]`);
  }
}
if (!legalDetails.legalWordingConfirmed) {
  console.log("Legal wording is a DRAFT (legalWordingConfirmed: false). Pending:");
  for (const item of pendingConfirmations) console.log(`  - ${item}`);
}
console.log("\nNothing is guessed: missing details are not shown, drafts are labelled, and each page says it is NOT FINAL.");
process.exit(1);
