#!/usr/bin/env python3
"""Compare server configurations on the labeled evaluation sets.

Usage:
  python3 eval/compare_configs.py DATABASE OUTDIR \\
      --config baseline \\
      --config think Address__ContextThink=true \\
      --config 8b Address__Model=qwen3:8b Address__ContextModel=qwen3:8b \\
      [--modes v1 v2] [--include-drafts]

Each --config is a name followed by environment overrides (ASP.NET configuration keys
with "__" separators). For each one, a server is started from bin/Debug on a free port
with Whisper disabled, the evaluations run against it, and the server is stopped. Before
each configuration, models loaded in Ollama are unloaded so the timings do not depend on
what ran before. Reports (which contain transcripts) are written to OUTDIR; keep them local.
Run `dotnet build` first.
"""
import argparse
import json
import os
from pathlib import Path
import socket
import statistics
import subprocess
import sys
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument('database')
parser.add_argument('outdir')
parser.add_argument('--config', nargs='+', action='append', required=True, metavar=('NAME', 'KEY=VALUE'))
parser.add_argument('--modes', nargs='+', choices=['v1', 'v2'], default=['v1', 'v2'])
parser.add_argument('--include-drafts', action='store_true')
parser.add_argument('--timeout', type=float, default=300, help='seconds per request (default 300)')
parser.add_argument('--v1-cases', help='labels for v1 (default eval/cases/transmission_support_cases.json)')
parser.add_argument('--transcripts', help='JSON {transmission id: text} replacing stored transcripts')
parser.add_argument('--v2-cases', help='labels for v2 (default eval/cases/transmission_sequence_cases.json)')
parser.add_argument('--ollama', default=os.environ.get('Address__OllamaUrl', 'http://127.0.0.1:11434'))
args = parser.parse_args()

out = Path(args.outdir)
out.mkdir(parents=True, exist_ok=True)
configs = []
for name, *pairs in args.config:
    if any('=' not in p for p in pairs):
        sys.exit(f'--config {name}: overrides must be KEY=VALUE')
    configs.append((name, dict(p.split('=', 1) for p in pairs)))


def ollama(path, body=None):
    url = args.ollama.rstrip('/') + path
    data = None if body is None else json.dumps(body).encode()
    with urllib.request.urlopen(urllib.request.Request(url, data=data, headers={'Content-Type': 'application/json'}),
                                timeout=120) as r:
        return json.load(r)


installed = {m['name'] for m in ollama('/api/tags')['models']}
for name, env in configs:
    for key in ('Address__Model', 'Address__ContextModel'):
        if env.get(key) and env[key] not in installed and env[key] + ':latest' not in installed:
            sys.exit(f'--config {name}: {env[key]} is not installed in Ollama (ollama pull {env[key]}).')


def unload_models():
    for model in ollama('/api/ps').get('models', []):
        ollama('/api/generate', {'model': model['name'], 'keep_alive': 0})


def free_port():
    with socket.socket() as probe:
        probe.bind(('127.0.0.1', 0))
        return probe.getsockname()[1]


def scores(report):
    rows = json.loads(report.read_text())
    result = {}
    for split in ('development', 'holdout'):
        subset = [r for r in rows if r.get('split') == split]
        if subset:
            result[split] = f'{sum(r["passed"] for r in subset)}/{len(subset)}'
    metrics = {}
    for row in rows:
        for metric, ok in row['checks'].items():
            passed, total = metrics.get(metric, (0, 0))
            metrics[metric] = (passed + bool(ok), total + 1)
    seconds = sorted(r['seconds'] for r in rows)
    result['metrics'] = metrics
    result['p50'] = statistics.median(seconds)
    result['p95'] = seconds[min(len(seconds) - 1, int(round(0.95 * (len(seconds) - 1))))]
    return result


summary = []
for name, overrides in configs:
    port = free_port()
    url = f'http://127.0.0.1:{port}'
    env = dict(os.environ, ASPNETCORE_ENVIRONMENT='Production', DOTNET_ENVIRONMENT='Production',
               Whisper__WhisperServerBinary='/nonexistent', Whisper__BasePort=str(free_port()),
               Address__OllamaUrl=args.ollama, **overrides)
    unload_models()
    log_path = out / f'{name}-server.log'
    with open(log_path, 'w') as log:
        server = subprocess.Popen(['dotnet', 'bin/Debug/net10.0/OpenScanner.AIServer.dll', '--urls', url],
                                  cwd=ROOT, env=env, stdout=log, stderr=log)
        try:
            for _ in range(200):
                try:
                    urllib.request.urlopen(url + '/models', timeout=2)
                    break
                except (urllib.error.URLError, ConnectionError):
                    time.sleep(0.2)
            else:
                sys.exit(f'{name}: server failed to start; see {log_path}')
            for mode in args.modes:
                report = out / f'{name}-{mode}.json'
                command = [sys.executable, str(ROOT / 'eval/evaluate_transmissions.py'),
                           '--timeout', str(args.timeout), args.database, url, str(report)]
                if mode == 'v2':
                    command.insert(2, '--v2')
                if args.include_drafts:
                    command.insert(2, '--include-drafts')
                if args.transcripts:
                    command[2:2] = ['--transcripts', args.transcripts]
                cases = args.v2_cases if mode == 'v2' else args.v1_cases
                if cases:
                    command[2:2] = ['--cases', cases]
                print(f'== {name} {mode}', flush=True)
                run = subprocess.run(command, capture_output=True, text=True)
                (out / f'{name}-{mode}.log').write_text(run.stdout + run.stderr)
                if not report.exists():
                    print(run.stdout[-2000:], run.stderr[-2000:])
                    summary.append((name, mode, None))
                    continue
                summary.append((name, mode, scores(report)))
                print(run.stdout.strip().splitlines()[-1], flush=True)
        finally:
            server.terminate()
            server.wait(timeout=30)

print('\n| config | mode | development | holdout | metrics | p50 | p95 |')
print('|---|---|---|---|---|---|---|')
for name, mode, s in summary:
    if s is None:
        print(f'| {name} | {mode} | failed | | | | |')
        continue
    metrics = ', '.join(f'{k} {p}/{t}' for k, (p, t) in s['metrics'].items())
    print(f'| {name} | {mode} | {s.get("development", "-")} | {s.get("holdout", "-")} | {metrics} '
          f'| {s["p50"]:.1f}s | {s["p95"]:.1f}s |')
(out / 'summary.json').write_text(json.dumps([{'config': n, 'mode': m, 'scores': s} for n, m, s in summary], indent=2) + '\n')
