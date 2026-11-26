# For the P2.2 marker check: report each file that has a Markers row (and the given file, if any): its counter value and marker count.
#   python markerdb.py <ddb> <counter data label> [file id]
# Prints e.g. "id=12 counter=3 markers=3 row=yes", or "none". Reads the database read-only.
import json, sqlite3, sys

ddb, label = sys.argv[1], sys.argv[2]
ids = {int(sys.argv[3])} if len(sys.argv) > 3 and sys.argv[3] else set()
c = sqlite3.connect(f'file:{ddb}?mode=ro', uri=True)
rows = {r[0]: r[1] for r in c.execute(f'SELECT Id, {label} FROM MarkersTable')}
out = []
for fid in sorted(set(rows) | ids):
    counter = c.execute(f'SELECT {label} FROM DataTable WHERE Id = ?', (fid,)).fetchone()
    points = rows.get(fid)
    n = 0 if points in (None, '') else len(json.loads(points))  # a JSON list of points (see MarkersForCounter.GetPointList)
    out.append(f"id={fid} counter={counter[0] if counter else '?'} markers={n} row={'yes' if fid in rows else 'no'}")
print('; '.join(out) if out else 'none')
