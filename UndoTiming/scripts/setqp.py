import json, sqlite3, sys
db = sys.argv[1]
items = [
    {"DataLabel": "Species", "Label": "Species", "Use": True, "Value": "Elk", "ControlType": "FixedChoice"},
    {"DataLabel": "Note0", "Label": "Note0", "Use": True, "Value": "QP", "ControlType": "Note"},
    {"DataLabel": "Flag0", "Label": "Flag0", "Use": True, "Value": "True", "ControlType": "Flag"},
]
c = sqlite3.connect(db)
c.execute("update ImageSetTable set QuickPasteTerms=?", (json.dumps([{"Title": "Test QP", "Items": items}]),))
c.commit()
print(c.execute("select QuickPasteTerms from ImageSetTable").fetchone()[0][:80])
