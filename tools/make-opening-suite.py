"""Builds the Arena's opening suite: balanced starting positions so matches don't keep repeating
the same game.

    python3 tools/make-opening-suite.py            (needs Stockfish installed: sudo apt install stockfish)

Takes every named opening position from src/RlChess.Web/wwwroot/openings.tsv (lichess's
public-domain opening list), asks Stockfish for a quick evaluation of each, and keeps the ones
where neither side is clearly better (within MAX_CP centipawns). Writes
src/RlChess.Arena/Data/openings-suite.epd: one FEN per line, then a tab and the opening name.
"""
import os
import shutil
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..")
SOURCE = os.path.join(ROOT, "src", "RlChess.Web", "wwwroot", "openings.tsv")
TARGET = os.path.join(ROOT, "src", "RlChess.Arena", "Data", "openings-suite.epd")
MAX_CP = 60
DEPTH = 14


def evaluate(fens):
    sf = subprocess.Popen([shutil.which("stockfish") or "/usr/games/stockfish"], stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, text=True, bufsize=1)

    def send(cmd):
        sf.stdin.write(cmd + "\n")
        sf.stdin.flush()

    def wait(prefix):
        while True:
            line = sf.stdout.readline()
            if not line:
                raise RuntimeError("Stockfish stopped")
            if line.startswith(prefix):
                return line

    send("uci"); wait("uciok")
    send("setoption name Hash value 32")
    out = []
    for fen in fens:
        send("ucinewgame"); send(f"position fen {fen}"); send(f"go depth {DEPTH}")
        score = None
        while True:
            line = sf.stdout.readline()
            if line.startswith("info") and " score " in line:
                parts = line.split()
                i = parts.index("score")
                score = ("mate", int(parts[i + 2])) if parts[i + 1] == "mate" else ("cp", int(parts[i + 2]))
            if line.startswith("bestmove"):
                break
        out.append(score)
    send("quit")
    return out


def main():
    rows = []
    with open(SOURCE, encoding="utf-8") as f:
        for line in f:
            parts = line.rstrip("\n").split("\t")
            if len(parts) < 3:
                continue
            fen4, eco, name = parts[0], parts[1], parts[2]
            board = fen4.split()[0]
            pieces = sum(ch.isalpha() for ch in board)
            if pieces < 28:  # keep it an opening: at most a couple of captures
                continue
            rows.append((fen4 + " 0 1", name))
    print(f"{len(rows)} candidate positions; evaluating at depth {DEPTH}...")
    threads = os.cpu_count() or 2
    chunks = [rows[i::threads] for i in range(threads)]
    with ThreadPoolExecutor(threads) as pool:
        results = list(pool.map(lambda c: list(zip(c, evaluate([r[0] for r in c]))), chunks))
    keep = []
    for chunk in results:
        for (fen, name), score in chunk:
            if score and score[0] == "cp" and abs(score[1]) <= MAX_CP:
                keep.append((fen, name))
    keep.sort()
    os.makedirs(os.path.dirname(TARGET), exist_ok=True)
    with open(TARGET, "w", encoding="utf-8") as f:
        for fen, name in keep:
            f.write(f"{fen}\t{name}\n")
    print(f"Kept {len(keep)} balanced positions (within {MAX_CP} centipawns) -> {os.path.relpath(TARGET, ROOT)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
