# For folderundo.ps1: the practice copy's Deployment2a name (level 3) and whether Station2 has data (level 2), with its name.
#   python folderdb.py <ddb>
import sqlite3, sys

c = sqlite3.connect(f'file:{sys.argv[1]}?mode=ro', uri=True)
d = c.execute("SELECT deployment_name FROM Level3 WHERE FolderDataPath = ?", ('Station2\\Deployment2a',)).fetchone()
s = c.execute("SELECT station_name FROM Level2 WHERE FolderDataPath = ?", ('Station2',)).fetchone()
print(f"Deployment2a name={d[0] if d else None!r}; Station2 {'absent' if s is None else f'name={s[0]!r}'}")
