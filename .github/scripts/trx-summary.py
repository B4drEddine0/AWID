"""Writes a short summary of a TRX file to the job summary: totals, every failed test with its duration and first error line, and the slowest tests.

It never changes the job's result. Its purpose is to tell a genuine failure (a fast, reproducible assertion) apart from a runner problem
(several unrelated tests that time out together, all of them slow) without re-running anything. See docs/ci-reliability.md.
"""
import os
import sys
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}


def seconds(duration: str) -> float:
    hours, minutes, rest = duration.split(":")
    return int(hours) * 3600 + int(minutes) * 60 + float(rest)


def main(path: str, title: str) -> None:
    if not os.path.exists(path):
        print(f"{path} not found: the tests did not produce a TRX file")
        return
    results = list(ET.parse(path).getroot().iterfind(".//t:UnitTestResult", NS))
    timed = [(seconds(r.get("duration", "0:0:0")), r) for r in results if r.get("duration")]
    failed = [(d, r) for d, r in timed if r.get("outcome") == "Failed"]
    lines = [f"### {title}", "", f"{len(results)} results, {len(failed)} failed, "
             f"{sum(1 for r in results if r.get('outcome') == 'NotExecuted')} skipped", ""]
    if failed:
        lines += ["**Failed**", "", "| s | test | first line of the error |", "|---:|---|---|"]
        for d, r in sorted(failed, key=lambda x: -x[0]):
            message = r.find(".//t:Message", NS)
            first = (message.text or "").strip().splitlines()[0][:160] if message is not None and message.text else ""
            lines.append(f"| {d:.1f} | `{r.get('testName')}` | {first.replace('|', '/')} |")
        lines.append("")
    lines += ["**Slowest 15**", "", "| s | outcome | test |", "|---:|---|---|"]
    for d, r in sorted(timed, key=lambda x: -x[0])[:15]:
        lines.append(f"| {d:.1f} | {r.get('outcome')} | `{r.get('testName')}` |")
    text = "\n".join(lines) + "\n"
    print(text)
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary:
        with open(summary, "a", encoding="utf-8") as handle:
            handle.write(text)


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2] if len(sys.argv) > 2 else "Test results")
