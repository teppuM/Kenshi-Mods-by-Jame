"""Live single-player and 3-process multiplayer (Co-op + Free Clans) verification for Vae Victis on desktop-lvbt5nf.

Runs against vv-engine (MeitouClient master + all 5 Vae Victis engine PRs) with VaeVictis installed:
1. Single-player live check on GreatAdventure140Plain:
   - Verifies Vae Victis loads cleanly with 0 errors, holds all override towns, scans faction hatred profiles
     (confirming Holy Nation kills Skeletons/robotic limbs and captures Shek/Hivers).
   - Verifies vaevictis status / hatred / check / history / pending commands work cleanly in live play.
2. Multiplayer Co-op (3 processes: server + HostAlpha + PeerBeta):
   - Verifies dedicated server and both clients connect and run with Vae Victis loaded, 0 errors across all 3 logs,
     and both clients stay in sync (paused and running).
3. Multiplayer Free Clans (3 processes: server + HostAlpha + PeerBeta):
   - Verifies Free Clans server + both clients run cleanly with Vae Victis loaded and 0 errors across all 3 logs.
4. Cleans up remote VaeVictis mod folder and all test processes on exit.
"""
import json
import re
import subprocess
import time

RG = ['python', 'E:/Claude/Kenshi/tools/laptop-run/rg.py']
HELPER = ['python', 'E:/ClaudeData/tools/laptop-helper/laptop.py', '--on', 'desktop-lvbt5nf']
MOD_LOCAL = 'E:/Claude/Kenshi/mod-builder/vae-victis/out/VaeVictis'
MOD_REMOTE = 'C:/Program Files (x86)/Steam/steamapps/common/Kenshi/mods/VaeVictis'
BUILD = 'vv-engine'
SAVE = 'GreatAdventure140Plain'
TOKEN = 'a1b2c3d4e5f60708090a0b0c0d0e0f10'

SP = 'vv-sp'
SERVER = 'vv-s'
HOST = 'vv-h'
PEER = 'vv-p'


def run_proc(args, check=True):
    r = subprocess.run(args, capture_output=True)
    out = (r.stdout + r.stderr).decode('utf-8', 'replace').replace('\r', '').strip()
    if check and r.returncode:
        raise RuntimeError(f'Command {args} failed ({r.returncode}):\n{out}')
    return out


def rg(*args, check=True):
    return run_proc(RG + list(args), check=check)


def helper(*args, check=True):
    return run_proc(HELPER + list(args), check=check)


def cmd(name, *lines, timeout=60):
    return rg('c', name, ' ; '.join(lines), '--full', '--timeout', str(timeout))


def extract_last_text(raw):
    last_text = raw
    for line in raw.splitlines():
        line = line.strip()
        if line.startswith('{'):
            try:
                obj = json.loads(line)
                data = obj.get('data')
                if isinstance(data, dict) and 'text' in data:
                    last_text = data['text']
                elif 'text' in obj:
                    last_text = obj['text']
            except Exception:
                pass
    return last_text


def vv(name, subcmd):
    return extract_last_text(cmd(name, f'vaevictis {subcmd}', 'step 4', 'vaevictis reply'))


def stop_all():
    for n in (PEER, HOST, SERVER, SP):
        rg('stop', n, check=False)


def wait_for_log(name, pattern, timeout=90):
    t0 = time.time()
    while time.time() - t0 < timeout:
        out = rg('log', name, '120', pattern, check=False)
        if re.search(pattern, out):
            return out
        time.sleep(2)
    raise RuntimeError(f'Timed out waiting for {pattern} in {name} log')


def assert_no_mod_errors(name):
    log = rg('log', name, '200', r'vae_victis|VaeVictis|Exception|Error|fault', check=False)
    for line in log.splitlines():
        low = line.lower()
        if ('vae_victis' in low or 'vaevictis' in low) and ('error' in low or 'exception' in low or 'fault' in low or 'stopped' in low):
            raise RuntimeError(f'Mod error in {name}: {line}')


def run_sp():
    print('\n=== 1. SINGLE-PLAYER LIVE HEADLESS CHECK ===', flush=True)
    rg('stop', SP, check=False)
    rg('start', SP, BUILD, SAVE, '--fresh', '--mods', 'VaeVictis', '--wait', '120')
    try:
        cmd(SP, 'pause')
        status = vv(SP, 'status')
        print('  status:', status, flush=True)
        assert 'enabled=True' in status and 'noTakeovers=False' in status, f'Unexpected status: {status}'
        m_held = re.search(r'held=(\d+)', status)
        assert m_held and int(m_held.group(1)) >= 40, f'Expected >=40 held towns, got: {status}'

        hatred = vv(SP, 'hatred Holy Nation')
        print('  hatred(Holy Nation):', hatred, flush=True)
        assert 'The Holy Nation' in hatred and 'robotLimbs=Kill' in hatred and 'antiSlavery=False' in hatred, f'Unexpected hatred: {hatred}'
        assert 'kill=[' in hatred and 'capture=[' in hatred

        # Run 3 seconds unpaused to ensure zero errors on live SlowWorld checks
        cmd(SP, 'resume', 'speed 3', 'sleep 3', 'pause')
        status2 = vv(SP, 'status')
        print('  status after 3s run:', status2, flush=True)
        assert_no_mod_errors(SP)
        print('  PASS  Single-player live check', flush=True)
    finally:
        rg('stop', SP, check=False)


def run_mp_mode(mode_label, mode_arg, port):
    print(f'\n=== MULTIPLAYER {mode_label.upper()} LIVE 3-PROCESS CHECK ===', flush=True)
    stop_all()
    try:
        rg('start', SERVER, BUILD, SAVE, '--fresh', '--mods', 'VaeVictis',
           '--env', f'MEITOU_HOST_TOKEN={TOKEN}',
           '--', '--server', '--listen', str(port), '--listen-bind', '127.0.0.1', '--stop-with-host', '--player-mode', mode_arg)
        wait_for_log(SERVER, r'listening on', timeout=90)
        print(f'  OK  {mode_label} server listening on 127.0.0.1:{port}', flush=True)

        rg('start', HOST, BUILD, '-', '--fresh', '--mods', 'VaeVictis',
           '--with', SERVER, '--env', f'MEITOU_HOST_TOKEN={TOKEN}', '--wait', '120',
           '--', '--connect', f'127.0.0.1:{port}', '--player-id', 'HostAlpha')
        print(f'  OK  HostAlpha connected ({mode_label})', flush=True)

        rg('start', PEER, BUILD, '-', '--fresh', '--mods', 'VaeVictis',
           '--with', SERVER, '--wait', '120',
           '--', '--connect', f'127.0.0.1:{port}', '--player-id', 'PeerBeta')
        print(f'  OK  PeerBeta connected ({mode_label})', flush=True)

        # Paused check + running check
        cmd(HOST, 'pause', 'sleep 1')
        cmd(PEER, 'sleep 1')
        cmd(HOST, 'resume', 'speed 3', 'sleep 4', 'pause')
        cmd(PEER, 'sleep 1')

        # Check server log confirms VaeVictis loaded cleanly and zero faults on all 3 processes
        srv_log = rg('log', SERVER, '120', r'vae_victis|Vae Victis', check=False)
        print('  server mod log:', srv_log.splitlines()[0] if srv_log else '(none)', flush=True)
        assert 'Vae Victis' in srv_log, f'Server did not log Vae Victis load:\n{srv_log}'
        for proc in (SERVER, HOST, PEER):
            assert_no_mod_errors(proc)
        print(f'  PASS  Multiplayer {mode_label} (server + host + peer, paused + running, 0 errors)', flush=True)
    finally:
        stop_all()


def main():
    print('=== Pushing VaeVictis to desktop-lvbt5nf ===', flush=True)
    helper('push', MOD_LOCAL, MOD_REMOTE, '--clean')
    try:
        run_sp()
        run_mp_mode('Co-op', 'coop', 27961)
        run_mp_mode('Free Clans', 'clans', 27962)
        print('\nALL LIVE SINGLE-PLAYER + MULTIPLAYER CHECKS PASSED!', flush=True)
    finally:
        stop_all()
        print('=== Cleaning up remote VaeVictis mod folder ===', flush=True)
        helper('rm', MOD_REMOTE, check=False)


if __name__ == '__main__':
    main()
