"""Compare timing CSVs from UndoTiming (median ms per operation and file count).
Usage: python -I compare.py label1=file1.csv label2=file2.csv ...
Rows are grouped by (operation, file count); undo notes (no time) are left out.
For each group: the number of measurements and the median time, per file.
The last column compares the final two files: (last - previous) / previous.
"""
import csv
import statistics
import sys
from collections import defaultdict

runs = []
for arg in sys.argv[1:]:
    label, path = arg.split("=", 1)
    groups = defaultdict(list)
    with open(path, encoding="utf-8") as f:
        for row in csv.DictReader(f):
            op = row["Operation"]
            if op == "Session start" or op.startswith("Undo "):
                continue
            groups[(op, int(row["Files"]))].append(float(row["Milliseconds"]))
    runs.append((label, groups))

keys = sorted({k for _, g in runs for k in g}, key=lambda k: (k[0], k[1]))
header = f"{'operation':<34}{'files':>8}" + "".join(f"{label + ' n':>9}{label + ' med':>13}" for label, _ in runs) + f"{'change':>9}"
print(header)
for key in keys:
    line = f"{key[0]:<34}{key[1]:>8}"
    medians = []
    for _, g in runs:
        values = g.get(key, [])
        med = statistics.median(values) if values else None
        medians.append(med)
        line += f"{len(values):>9}" + (f"{med:>13.2f}" if med is not None else f"{'-':>13}")
    if len(medians) >= 2 and medians[-1] is not None and medians[-2]:
        line += f"{(medians[-1] - medians[-2]) / medians[-2] * 100:>8.1f}%"
    print(line)
