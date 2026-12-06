"""Same-input, offline acceptance of the original/candidate/rollback ZIP."""
import json
import sys
import zipfile

with zipfile.ZipFile(sys.argv[1]) as archive:
    names = [n.replace("\\", "/") for n in archive.namelist() if not n.endswith("/")]
    bad = archive.testzip()
    data = {
        "zip_integrity": "PASS" if bad is None else "FAIL",
        "csharp_files": sum(n.endswith(".cs") for n in names),
        "local_html": sum(n.endswith("wwwroot/index.html") for n in names),
        "packaged_exe": sum(n.endswith("NodeController.exe") for n in names),
    }
    data["first_package_ready"] = bool(data["csharp_files"] and data["local_html"] and data["packaged_exe"] == 1 and bad is None)
    print(json.dumps(data, ensure_ascii=False, sort_keys=True))
    sys.exit(0 if data["first_package_ready"] else 2)
