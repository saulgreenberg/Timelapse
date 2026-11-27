# A fingerprint of one file's complete record: its data row, Markers row, detections and their video rows, every column as stored.
#   python filerecord.py <ddb> <file id>
# Prints "<hash> (data=1 markers=1 detections=2 videos=0)", or "absent (...)" when the file has no data row. Reads the database read-only.
import hashlib, sqlite3, sys

ddb, fid = sys.argv[1], int(sys.argv[2])
c = sqlite3.connect(f'file:{ddb}?mode=ro', uri=True)
def table_exists(t): return c.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name=?", (t,)).fetchone() is not None
def rows(sql, args):
    cur = c.execute(sql, args)
    names = [d[0] for d in cur.description]
    return sorted(tuple(zip(names, (None if v is None else str(v) for v in r))) for r in cur.fetchall())
data = rows('SELECT * FROM DataTable WHERE Id = ?', (fid,))
markers = rows('SELECT * FROM MarkersTable WHERE Id = ?', (fid,))
detections = rows('SELECT * FROM Detections WHERE Id = ?', (fid,)) if table_exists('Detections') else []
videos = rows('SELECT * FROM DetectionsVideo WHERE DetectionID IN (SELECT DetectionID FROM Detections WHERE Id = ?)', (fid,)) if table_exists('DetectionsVideo') else []
counts = f'data={len(data)} markers={len(markers)} detections={len(detections)} videos={len(videos)}'
if not data and not markers and not detections:
    print(f'absent ({counts})')
else:
    print(f"{hashlib.sha256(repr((data, markers, detections, videos)).encode()).hexdigest()[:16]} ({counts})")
