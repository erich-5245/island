"""Build site/changelog.html from CHANGELOG.md, the same file the app shows.

Runs on every website deploy (.github/workflows/pages.yml). For a local preview:
    python tools/site/make-changelog.py
Reads the same Markdown subset as src/Modules/Island.Modules.Update/Changelog.cs.
"""
import html
import re
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]


def parse(markdown):
    releases = []
    for raw in markdown.splitlines():
        line = raw.rstrip()
        if line.startswith("## "):
            version, _, date = re.sub(r"\s+[—–-]\s+", "\0", line[3:].strip(), count=1).partition("\0")
            releases.append({"version": version, "date": date, "sections": []})
        elif not releases:
            continue
        elif line.startswith("### "):
            releases[-1]["sections"].append((line[4:].strip(), []))
        elif line.startswith(("- ", "* ")):
            if not releases[-1]["sections"]:
                releases[-1]["sections"].append(("", []))
            releases[-1]["sections"][-1][1].append(line[2:].strip())
        elif line.startswith("  ") and line.strip() and releases[-1]["sections"] and releases[-1]["sections"][-1][1]:
            releases[-1]["sections"][-1][1][-1] += " " + line.strip()  # one item over several lines
    return releases


def item(text):
    text = html.escape(text.replace("**", "").replace("`", ""), quote=False)
    # "Name：what it does" → the name stands out, so the list can be skimmed.
    lead = re.match(r"[^：。，；]{1,24}：", text)
    if lead:
        text = f"<b>{lead[0]}</b>{text[lead.end():]}"
    return f"          <li>{text}</li>"


def release(entry, latest):
    version, date = html.escape(entry["version"]), html.escape(entry["date"])
    out = [f'    <li class="log-item{" latest" if latest else ""}" id="v{version}">',
           '      <div class="log-head">',
           f'        <h2><a href="#v{version}">{version}</a></h2>']
    if latest:
        out.append('        <span class="log-new">最新</span>')
    if date:
        out.append(f'        <time datetime="{date}">{date.replace("-", "/")}</time>')
    out += ["      </div>", '      <div class="log-body">']
    for title, items in entry["sections"]:
        if not items:
            continue
        if title:
            out.append(f"        <h3>{html.escape(title)}</h3>")
        out += ["        <ul>", *map(item, items), "        </ul>"]
    out += ["      </div>", "    </li>"]
    return "\n".join(out)


def main():
    releases = parse((ROOT / "CHANGELOG.md").read_text(encoding="utf-8-sig"))
    if not releases or not all(any(items for _, items in r["sections"]) for r in releases):
        sys.exit("CHANGELOG.md: no releases found, or a release without any items")
    page = (HERE / "changelog.template.html").read_text(encoding="utf-8")
    page = page.replace("{{latest}}", html.escape(releases[0]["version"]))
    page = page.replace("{{releases}}", "\n".join(release(r, i == 0) for i, r in enumerate(releases)))
    (ROOT / "site" / "changelog.html").write_text(page, encoding="utf-8", newline="\n")
    print(f"site/changelog.html: {len(releases)} versions, latest {releases[0]['version']}")


if __name__ == "__main__":
    main()
