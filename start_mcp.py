"""Relocatable MCP launcher; no real state or tokens used for setup's --check."""
import os, sys, tempfile
from pathlib import Path
root=Path(__file__).resolve().parent
os.chdir(root)
tmp=root/'.research/tmp'
tmp.mkdir(parents=True,exist_ok=True)
for key in ['TEMP','TMP','TMPDIR']:
    os.environ[key]=str(tmp)
tempfile.tempdir=str(tmp)
from brain.mcp_server import main
if __name__=='__main__':
    if sys.argv[1:] == ['--check']:
        with tempfile.TemporaryDirectory(dir=tmp) as d:
            os.environ.update(MEMORY_DIR=d,BRIDGE_TOKEN_FILE=d+'/absent.json',GTNH_MIRROR_NOTES='')
            raise SystemExit(main(['--repo-root',str(root),'--env',d+'/absent.env']))
    raise SystemExit(main(['--repo-root',str(root),'--mirror-notes',str(root/'Live/notes.md')]))
