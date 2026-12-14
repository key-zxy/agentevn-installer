import json
import os
from pathlib import Path

root = Path(os.environ["AGENTENV_PROJECT_ROOT"])
present = (root / ".agentenv-probe-demo").is_file()
print(json.dumps({"status": "installed", "version": "1.2.0"} if present else {"status": "missing"}))
