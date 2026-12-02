"""Builds the website's puzzle set from the lichess puzzle database (public domain, CC0):
https://database.lichess.org/#puzzles

    curl -s https://database.lichess.org/lichess_db_puzzle.csv.zst | zstd -dc | python3 tools/make-puzzles.py

Reads the CSV on stdin and keeps well-tested, popular puzzles, spread evenly over ratings
(PER_BAND per 100 rating points), writing src/RlChess.Web/wwwroot/puzzles.tsv with columns:
id, FEN (before the opponent's last move), moves (UCI; the first is the opponent's move that
sets the puzzle up), rating, themes.
"""
import csv
import os
import sys

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")
TARGET = os.path.join(ROOT, "src", "RlChess.Web", "wwwroot", "puzzles.tsv")
PER_BAND = 120
LOW, HIGH = 400, 3000


def main():
    bands = {}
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
        if all(len(bands.get(b, [])) >= PER_BAND for b in range(LOW // 100, HIGH // 100)):
            break
    rows = [r for b in sorted(bands) for r in bands[b]]
    with open(TARGET, "w", encoding="utf-8") as f:
        for r in rows:
            f.write("\t".join(str(x) for x in r) + "\n")
    print(f"Read {seen:,} puzzles; kept {len(rows):,} -> {os.path.relpath(TARGET, ROOT)}")


if __name__ == "__main__":
    main()
