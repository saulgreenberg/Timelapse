# A fingerprint (hash) of the values a CSV import changes: for each (RelativePath, File) row of the CSV, its data fields.
#   python fingerprint.py <ddb> <csv> db   -> the fingerprint of those fields as now in the database
#   python fingerprint.py <ddb> <csv> csv  -> the fingerprint the database would have once the CSV is imported
# Rows are sorted, so the two can be compared. Reads the database read-only (Timelapse may have it open).
import csv, hashlib, sqlite3, sys

ddb, csv_path, what = sys.argv[1], sys.argv[2], sys.argv[3]
with open(csv_path, newline='', encoding='utf-8') as f:
    reader = csv.reader(f)
    header = next(reader)
    fields = header[2:]
    csv_rows = {(r[1], r[0]): r[2:] for r in reader}

if what == 'csv':
    rows = sorted((k, tuple(v)) for k, v in csv_rows.items())
else:
    c = sqlite3.connect(f'file:{ddb}?mode=ro', uri=True)
    cols = ', '.join(f'CAST({x} AS TEXT)' for x in fields)
    rows = sorted(((rp, fi), tuple('' if v is None else v for v in vals))
                  for rp, fi, *vals in c.execute(f'SELECT RelativePath, File, {cols} FROM DataTable')
                  if (rp, fi) in csv_rows)
h = hashlib.sha256(repr(rows).encode()).hexdigest()[:16]
print(f'{h} ({len(rows)} rows)')
