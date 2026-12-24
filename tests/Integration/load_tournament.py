"""Exercise Tournament over loopback HTTP with synthetic captains and fresh SQLite per size."""
import argparse
import concurrent.futures
import json
import math
import os
from pathlib import Path
import secrets
import sys
import tempfile
import time

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from tournament_http import launch, request, stop

SIZES = [(10, 10), (50, 20), (100, 25), (128, 32)]


def run(count, tasks, assembly):
    with tempfile.TemporaryDirectory() as directory, open(os.devnull, 'wb') as log:
        root = Path(directory)
        actors = {f'c{i}': dict(Role='Captain', Token=secrets.token_hex(32)) for i in range(count)}
        owner = secrets.token_hex(32)
        actors['owner'] = dict(Role='Organizer', Token=owner)
        (root / 'appsettings.json').write_text(json.dumps({'TournamentAuth': {'Actors': actors},
            'ConnectionStrings': {'Tournament': f'Data Source={root / "cup.db"}'}}))
        env = {k:v for k,v in os.environ.items() if not k.lower().startswith(('tournamentauth', 'connectionstrings'))}
        process, base = launch(os.environ.get('DOTNET_HOST_PATH','dotnet'), assembly, root, env, log)
        try:
            revision = None
            def command(suffix, body=None, token=owner, method='POST'):
                nonlocal revision
                start = time.perf_counter()
                code, value = request(base, method, '/tournaments' + suffix, token=token,
                                      key=secrets.token_hex(10), revision=revision, body=body)
                assert code in (200, 201), (suffix, code, value)
                revision = value['revision']
                return round((time.perf_counter()-start)*1000, 3)

            command('', dict(id='cup', name='Load', starts='2090-05-01T10:00:00Z', ends='2090-05-01T18:00:00Z',
                             regulation='Load', jury=['j1','j2'], senior='j1'))
            for game in ['g1','g2']:
                command('/cup/games/'+game, dict(id=game, type='Math', solutionSeconds=90, appealSeconds=3690,
                    modifiers={'normal':1}, tasks=[dict(id=f'q{j}', statement='Question', reference='Answer',
                    correct=10, incorrect=0) for j in range(tasks)]), method='PUT')
            command('/cup/publish')
            times = []
            for i in range(count):
                captain = f'c{i}'
                times.append(command('/cup/teams', dict(id=f't{i}', name=f'Team {i}', captain=captain,
                    members=[captain]+[f'p{i}_{j}' for j in range(3)]), actors[captain]['Token']))
            start_ms = command('/cup/start')
            def view(_):
                begin = time.perf_counter()
                code, data = request(base, 'GET', '/tournaments/cup')
                assert code == 200 and len(data['teams']) == count
                return round((time.perf_counter()-begin)*1000,3)
            with concurrent.futures.ThreadPoolExecutor(8) as pool:
                reads = list(pool.map(view, range(16), timeout=30))
            def summary(xs):
                return {f'p{p}': sorted(xs)[math.ceil(len(xs)*p/100)-1] for p in (50,95,99)}
            print(json.dumps(dict(teams=count,tasks=tasks,registration_ms=summary(times),start_ms=start_ms,
                                  read_ms=summary(reads),requests=count+21,errors=0)), flush=True)
        finally:
            stop(process)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--quick', action='store_true')
    parser.add_argument('--extended', action='store_true', help='Only after all services accept 500 x 25')
    args = parser.parse_args()
    dll = Path('src/Tournament/bin/Debug/net10.0/Tournament.dll').resolve()
    for size in (SIZES[:1] if args.quick else SIZES + ([(500,25)] if args.extended else [])):
        run(*size, dll)
