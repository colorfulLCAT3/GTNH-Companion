"""Create machine-local MCP settings. Never logs into a server or changes a user's global configuration."""
from pathlib import Path
import sys, json, os, subprocess, re, argparse
root = Path(__file__).resolve().parent
os.chdir(root)
if sys.version_info < (3,11):
    raise SystemExit("Use Python 3.11 or later")
parser = argparse.ArgumentParser()
parser.add_argument('--player')
parser.add_argument('--owner')
args = parser.parse_args()
if args.player or args.owner:
    if not all(re.fullmatch('[a-zA-Z0-9_]{1,16}', a or '') for a in (args.player, args.owner)) or args.player.casefold() == args.owner.casefold():
        parser.error('Specify distinct --player and --owner names')
    cfg = root / 'data/local/brain.env'
    cfg.parent.mkdir(exist_ok=True, parents=True)
    if cfg.exists():
        parser.error('Edit existing data/local/brain.env directly. No changes made.')
    with cfg.open('x', encoding='utf8') as stream:
        stream.write(f'BOT_NAME={args.player}\nOWNER_PLAYERS={args.owner}\nREQUIRE_MENTION=true\nRESPOND_TO_NON_OWNERS=false\nMINING_ALLOW_XRAY=false\n')
tmp=root/'.research/tmp'
tmp.mkdir(parents=True,exist_ok=True)
cmd=[sys.executable,'-B','-X','utf8',str(root/'start_mcp.py')]
q=lambda s:json.dumps(s,ensure_ascii=False)
(root/'plugin/gtnh-companion/mcp_config.json').write_text(json.dumps({'mcpServers':{'game':{'command':cmd[0],'args':cmd[1:]}}},ensure_ascii=False,indent=2)+'\n',encoding='utf8')
(root/'codex-mcp.toml').write_text('[mcp_servers.gtnh_companion]\ncommand = '+q(cmd[0])+'\nargs = '+q(cmd[1:])+'\n',encoding='utf8')
print("Antigravity: plugin/gtnh-companion/mcp_config.json")
print("Codex: codex-mcp.toml")
print("Optional Codex CLI command (PowerShell):")
print("codex mcp add gtnh_companion -- " + ' '.join("'"+s.replace("'","''")+"'" for s in cmd))
print("Offline check. No connection to Minecraft.")
msg=[('initialize',{'protocolVersion':'2024-11-05','capabilities':{},'clientInfo':{'name':'smoke','version':'1'}}),('tools/list',{}),('tools/call',{'name':'search_memory','arguments':{}})]
wire=''.join(json.dumps(dict(jsonrpc='2.0',id=i,method=m,params=p))+'\n' for i,(m,p) in enumerate(msg))
p=subprocess.run(cmd+['--check'],input=wire,capture_output=True,encoding='utf8',timeout=25)
if p.returncode:
    raise SystemExit(p.stderr)
a,b,c=map(json.loads,p.stdout.splitlines())
if 'result' not in a or 'tools' not in b.get('result',{}) or c.get('result',{}).get('isError') or 'landmarks' not in str(c):
    raise SystemExit('Offline MCP check failed. Check Python version and catalog files.')
print('MCP OK, tools:',len(b['result']['tools']),'| offline memory OK')
