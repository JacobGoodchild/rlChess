"""Builds the website's puzzle set from the lichess puzzle database (public domain, CC0):
https://database.lichess.org/#puzzles

    curl -s https://database.lichess.org/lichess_db_puzzle.csv.zst | zstd -dc | python3 tools/make-puzzles.py

Reads the CSV on stdin and keeps well-tested, popular puzzles, spread evenly over ratings
(PER_BAND per 100 rating points), writing src/RlChess.Web/wwwroot/puzzles.tsv with columns:
id, FEN (before the opponent's last move), moves (UCI; the first is the opponent's move that
sets the puzzle up), rating, themes.

It also writes one file per lesson theme, src/RlChess.Web/wwwroot/puzzles/<theme>.tsv (same columns,
THEME_PER_BAND per 100 rating points), for the exercises after each lesson. The themes are read from the
lessons (wwwroot/lessons/*.json, "themes"). The website downloads a theme file only when a lesson needs
it, and falls back to the main set when there isn't one.
"""
import csv
import glob
import json
import os
import sys

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")
TARGET = os.path.join(ROOT, "src", "RlChess.Web", "wwwroot", "puzzles.tsv")
PER_BAND = 120
THEME_PER_BAND = 40
THEME_DIR = os.path.join(ROOT, "src", "RlChess.Web", "wwwroot", "puzzles")
LESSON_DIR = os.path.join(ROOT, "src", "RlChess.Web", "wwwroot", "lessons")


def lesson_themes():
    themes = set()
    for path in glob.glob(os.path.join(LESSON_DIR, "*.json")):
        if os.path.basename(path) == "index.json":
            continue
        with open(path, encoding="utf-8") as f:
            themes.update(json.load(f).get("themes", []))
    return sorted(themes)
LOW, HIGH = 400, 3000


def main():
    bands = {}
    wanted = lesson_themes()
    themed = {t: {} for t in wanted}
    reader = csv.reader(sys.stdin)
    header = next(reader)
    col = {name: i for i, name in enumerate(header)}
    seen = 0
    for row in reader:
        seen += 1
        try:
            rating = int(row[col["Rating"]])
            deviation = int(row[col["RatingDeviation"]])
            popularity = int(row[col["Popularity"]])
            plays = int(row[col["NbPlays"]])
        except (ValueError, IndexError):
            continue
        if deviation > 90 or popularity < 85 or plays < 300 or not (LOW <= rating < HIGH):
            continue
        band = rating // 100
        bucket = bands.setdefault(band, [])
        if len(bucket) < PER_BAND:
            themes = " ".join(t for t in row[col["Themes"]].split() if t not in ("short", "long", "veryLong", "oneMove"))
            bucket.append((row[col["PuzzleId"]], row[col["FEN"]], row[col["Moves"]], rating, themes))
        puzzle_themes = row[col["Themes"]].split()
        for t in wanted:
            if t in puzzle_themes:
                tb = themed[t].setdefault(band, [])
                if len(tb) < THEME_PER_BAND:
                    keep = " ".join(x for x in puzzle_themes if x not in ("short", "long", "veryLong", "oneMove"))
                    tb.append((row[col["PuzzleId"]], row[col["FEN"]], row[col["Moves"]], rating, keep))
    rows = [r for b in sorted(bands) for r in bands[b]]
    with open(TARGET, "w", encoding="utf-8") as f:
        for r in rows:
            f.write("\t".join(str(x) for x in r) + "\n")
    print(f"Read {seen:,} puzzles; kept {len(rows):,} -> {os.path.relpath(TARGET, ROOT)}")
    os.makedirs(THEME_DIR, exist_ok=True)
    for t in wanted:
        trows = [r for b in sorted(themed[t]) for r in themed[t][b]]
        if not trows:
            continue
        out = os.path.join(THEME_DIR, t + ".tsv")
        with open(out, "w", encoding="utf-8") as f:
            for r in trows:
                f.write("\t".join(str(x) for x in r) + "\n")
        print(f"  {t}: {len(trows):,} -> {os.path.relpath(out, ROOT)}")


if __name__ == "__main__":
    main()
