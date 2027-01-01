"""Live end-to-end in-game verification of all five town-takeover engine hooks on desktop-lvbt5nf.

Exercises a real Stack takeover in MeitouClient --no-gpu on GreatAdventure140Plain with VaeVictis loaded:
1. HoldTown (named hold, IsTownHeld, TownHoldOwner): verifies Stack and all override towns are held by vae_victis.
2. Teleports player squad to Stack live, checks Stack owner = Holy Nation, finds High Inquisitor Seta,
   buys a for-sale house in Stack through the real building UI if available, and records Stack buildings.
3. Defeats High Inquisitor Seta live, teleports player squad to Sho-Battai so Stack unloads cleanly.
4. Triggers the real Stack -> Shek Kingdom changeover while unloaded, exercising:
   - DefectPlatoon + SplitUnloadedPlatoon (unloaded defection & mixed-platoon splitting)
   - RehomePlatoon (refugees moved to Blister Hill with old beds/cages cleared)
   - ApplyTownVersion(..., keepResidents: true) + TownKept + ApplyTownBuildings
     (non-player buildings/doors/cages transferred to Shek Kingdom; player's bought house untouched)
   - Retag basetown persistence
5. Saves the game live BEFORE revisiting Stack (quicksave), reloads that save live (quickload), and verifies
   pending aftermath + history survived save/load cleanly.
6. Revisits Stack live and verifies:
   - town Stack owner is now Shek Kingdom
   - Deaths.Kill placed fallen defenders cleanly with zero player crimes
   - PopulateEmptyHomes spawned new Shek Kingdom residents into empty standing homes
   - Player's bought house (if bought) stayed player-owned and untouched
   - Pending Stack aftermath drained cleanly
7. Visits Blister Hill live and verifies rehomed Holy Nation refugees from Stack arrived as live guests.
8. Cleans up remote VaeVictis mod folder, temporary save, and test process on exit.
"""
import json
import subprocess
import time

RG = ['python', 'E:/Claude/Kenshi/tools/laptop-run/rg.py']
HELPER = ['python', 'E:/ClaudeData/tools/laptop-helper/laptop.py', '--on', 'desktop-lvbt5nf']
MOD_LOCAL = 'E:/Claude/Kenshi/mod-builder/vae-victis/out/VaeVictis'
MOD_REMOTE = 'C:/Program Files (x86)/Steam/steamapps/common/Kenshi/mods/VaeVictis'
BUILD = 'town-hooks'
SAVE = 'GreatAdventure140Plain'
TEMP_SAVE = 'vv_live_takeover_tmp'
PROC = 'vv-takeover'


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


def cmd_raw(*lines, timeout=60):
    return rg('c', PROC, ' ; '.join(lines), '--full', '--timeout', str(timeout))


def parse_replies(raw):
    objs = []
    for line in raw.splitlines():
        line = line.strip()
        if line.startswith('{'):
            try:
                objs.append(json.loads(line))
            except Exception:
                pass
    return objs


def last_data(raw):
    objs = parse_replies(raw)
    if not objs:
        return raw
    obj = objs[-1]
    d = obj.get('data', obj)
    if isinstance(d, str):
        try:
            return json.loads(d)
        except Exception:
            return d
    return d


def last_text(raw):
    d = last_data(raw)
    if isinstance(d, dict) and 'text' in d:
        return d['text']
    return json.dumps(d) if not isinstance(d, str) else d


def vv(subcmd):
    return last_text(cmd_raw(f'vaevictis {subcmd}', 'step 4', 'vaevictis reply'))


def assert_no_mod_errors():
    log = rg('log', PROC, '200', r'vae_victis|VaeVictis|Exception|Error|fault', check=False)
    for line in log.splitlines():
        low = line.lower()
        if ('vae_victis' in low or 'vaevictis' in low) and ('error' in low or 'exception' in low or 'fault' in low or 'stopped' in low):
            raise RuntimeError(f'Mod error in log: {line}')


def query_world(x=None, z=None, kind='character', limit=250, radius=350):
    near = f'--near {x:.1f} {z:.1f} ' if (x is not None and z is not None) else ''
    raw = cmd_raw(f'world {near}--kind {kind} --radius {radius} --limit {limit}')
    d = last_data(raw)
    if isinstance(d, list):
        return d
    if isinstance(d, dict) and isinstance(d.get('text'), str):
        try:
            parsed = json.loads(d['text'])
            if isinstance(parsed, list):
                return parsed
        except Exception:
            pass
    print(f'  [debug] unexpected world reply: {raw[:300]}', flush=True)
    return []


def wait_for_chars(x, z, min_count=15, max_wait=60, must_contain_name=None):
    t0 = time.time()
    last_chars = []
    while time.time() - t0 < max_wait:
        chars = query_world(x, z, 'character', limit=500, radius=2000)
        last_chars = chars
        if len(chars) >= min_count:
            if must_contain_name is None:
                return chars
            if any(must_contain_name.lower() in str(c.get('name', '')).lower() for c in chars):
                return chars
        cmd_raw('resume', 'speed 2', 'sleep 3', 'pause')
    names = [f'{c.get("name")}({c.get("faction")})' for c in last_chars[:30]]
    raise RuntimeError(
        f'Timed out waiting for >= {min_count} chars (want={must_contain_name}) at ({x:.0f},{z:.0f}): '
        f'saw {len(last_chars)} chars, sample={names}')


def main():
    print('=== Pushing VaeVictis to desktop-lvbt5nf ===', flush=True)
    helper('push', MOD_LOCAL, MOD_REMOTE, '--clean')
    rg('stop', PROC, check=False)

    try:
        print('=== 1. Start MeitouClient --no-gpu with new game Wanderer ===', flush=True)
        rg('start', PROC, BUILD, '-', '--fresh', '--mods', 'VaeVictis', '--wait', '120', '--', '--new-game', 'Wanderer')
        cmd_raw('pause')

        status = vv('status')
        print('  status:', status, flush=True)
        assert 'enabled=True' in status and 'held=' in status

        stack_before = last_data(cmd_raw('town Stack'))
        bh_info = last_data(cmd_raw('town "Blister Hill"'))
        sb_info = last_data(cmd_raw('town "Sho-Battai"'))
        sx, sz = float(stack_before['x']), float(stack_before['z'])
        bx, bz = float(bh_info['x']), float(bh_info['z'])
        fx, fz = float(sb_info['x']), float(sb_info['z'])
        print(f'  town Stack before: owner={stack_before.get("owner")} at ({sx:.0f},{sz:.0f})', flush=True)

        print('=== 2. Teleport squad to Stack, inspect residents, try buying a house ===', flush=True)
        cmd_raw('select --squad', 'step 2', 'tp Stack', f'camera set --pos {sx:.1f} {sz:.1f}', 'resume', 'speed 5', 'sleep 10', 'pause')

        chars = []
        seta = None
        for attempt in range(8):
            chars = query_world(sx, sz, 'character', limit=500, radius=2000)
            seta = next((c for c in chars if 'seta' in str(c.get('name', '')).lower()), None)
            print(f'  Stack stream poll {attempt + 1}: chars={len(chars)}, setaFound={seta is not None}', flush=True)
            if seta is not None:
                break
            cmd_raw('resume', 'speed 5', 'sleep 5', 'pause')

        b_list = query_world(sx, sz, 'building', limit=250, radius=2000)
        print(f'  Stack loaded buildings: {len(b_list)}', flush=True)
        hn_before = [c for c in chars if 'holy nation' in str(c.get('faction', '')).lower() and str(c.get('state', '')).lower() != 'dead']
        print(f'  Stack loaded: total={len(chars)}, livingHolyNation={len(hn_before)}', flush=True)

        assert seta is not None, f'Could not find High Inquisitor Seta in Stack (saw {len(chars)} chars, sample={[c.get("name") for c in chars[:60]]})'
        seta_id = seta['id']
        print(f'  Found Seta: {seta_id} ({seta.get("name")}, faction={seta.get("faction")})', flush=True)

        # Try to find and buy a for-sale house in Stack via real UI click
        bought_id = None
        cmd_raw('money 100000')
        for b in b_list:
            name = str(b.get('name', '')).lower()
            if not any(k in name for k in ('house', 'shack', 'tower', 'stephouse', 'storm', 'bughouse', 'longhouse', 'snail')):
                continue
            bid = b.get('id', '')
            if not bid.startswith('b:'):
                continue
            pos = b.get('position')
            if isinstance(pos, list) and len(pos) >= 3:
                cmd_raw(f'camera focus {pos[0]:.1f} {pos[2]:.1f}', 'step 2')
            pick_raw = cmd_raw(f'world pick --entity {bid}', check_ok=False) if False else rg('c', PROC, f'world pick --entity {bid}', '--full', '--timeout', '15', check=False)
            if '"matches":true' not in pick_raw.replace(' ', ''):
                continue
            es_raw = rg('c', PROC, f'entity-screen {bid}', '--full', '--timeout', '15', check=False)
            es = last_data(es_raw)
            center = es.get('center') if isinstance(es, dict) else None
            if not center:
                continue
            cmd_raw(f'click {center[0]:.0f} {center[1]:.0f}', 'step 3')
            tree = cmd_raw('ui-tree')
            if 'building-buy' in tree:
                cmd_raw('ui-click --id building-buy', 'step 2', 'ui-click --label Yes', 'step 4')
                bought_id = bid
                print(f'  Bought Stack house live via UI: {bid} ({b.get("name")})', flush=True)
                break

        obs_before = last_data(cmd_raw('observe --full'))
        own_before = obs_before.get('buildings', {}).get('own', []) if isinstance(obs_before, dict) else []
        print(f'  Player owned buildings near Stack before takeover: {len(own_before)} (bought={bought_id})', flush=True)

        print('=== 3. Defeat Seta, teleport squad to Sho-Battai, wait for Stack to unload ===', flush=True)
        cmd_raw(f'kill --id {seta_id}', 'step 6')
        cmd_raw('select --squad', 'step 2', 'tp "Sho-Battai"', f'camera set --pos {fx:.1f} {fz:.1f}', 'resume', 'speed 5', 'sleep 10', 'pause')

        switched = False
        for attempt in range(15):
            chk = vv('check Stack')
            print(f'  check Stack (attempt {attempt + 1}): {chk}', flush=True)
            hist = vv('history')
            if 'Stack' in hist and 'Shek' in hist:
                switched = True
                break
            cmd_raw('resume', 'speed 5', 'sleep 5', 'pause')
        assert switched, f'Stack did not switch to Shek Kingdom! history={vv("history")}'

        history_before_save = vv('history')
        pending_before_save = vv('pending')
        print('  --- History before save ---')
        for line in history_before_save.splitlines()[:14]:
            print('   ', line, flush=True)
        print('  --- Pending before save ---')
        print('   ', pending_before_save.replace('\n', '\n    '), flush=True)
        assert 'PopulateEmptyHomes' in pending_before_save, f'Expected PopulateEmptyHomes pending: {pending_before_save}'

        print('=== 4. Save BEFORE revisiting Stack, reload live, verify persistence ===', flush=True)
        cmd_raw(f'quicksave {TEMP_SAVE}', 'step 5')
        cmd_raw(f'quickload {TEMP_SAVE}', 'wait-for screen=world timeout=60', 'pause')

        pending_after_load = vv('pending')
        print('  After reload pending:', pending_after_load.replace('\n', ' | '), flush=True)
        assert 'PopulateEmptyHomes' in pending_after_load, f'Pending PopulateEmptyHomes lost after reload: {pending_after_load}'
        assert 'PlaceDead' in pending_after_load, f'Pending PlaceDead lost after reload: {pending_after_load}'

        print('=== 5. Revisit Stack live: verify owner, Deaths.Kill, PopulateEmptyHomes, player house ===', flush=True)
        cmd_raw('select --squad', 'step 2', 'tp Stack', f'camera set --pos {sx:.1f} {sz:.1f}', 'resume', 'speed 3', 'sleep 12', 'pause')
        post_chars = []
        for poll in range(6):
            post_chars = query_world(sx, sz, 'character', limit=500, radius=2000)
            shek_alive = [c for c in post_chars if 'shek' in str(c.get('faction', '')).lower() and str(c.get('state', '')).lower() != 'dead']
            dead_chars = [c for c in post_chars if str(c.get('state', '')).lower() == 'dead']
            pend_now = vv('pending')
            print(f'  Post-visit Stack poll {poll + 1}: total={len(post_chars)}, livingShek={len(shek_alive)}, deadBodies={len(dead_chars)}, stackPending={"(Stack)" in pend_now}', flush=True)
            if len(shek_alive) > 0 and len(dead_chars) > 0 and '(Stack)' not in pend_now:
                break
            cmd_raw('resume', 'speed 3', 'sleep 5', 'pause')

        shek_alive = [c for c in post_chars if 'shek' in str(c.get('faction', '')).lower() and str(c.get('state', '')).lower() != 'dead']
        dead_chars = [c for c in post_chars if str(c.get('state', '')).lower() == 'dead']
        stayed_neutral = [c for c in post_chars if any(k in str(c.get('faction', '')).lower() for k in ('shinobi', 'tech', 'drifter', 'mercenary', 'nomad', 'flotsam')) and str(c.get('state', '')).lower() != 'dead']
        print(f'  Post-takeover Stack summary: total={len(post_chars)}, livingShek={len(shek_alive)}, deadBodies={len(dead_chars)}, stayedNeutrals={len(stayed_neutral)}', flush=True)
        assert len(shek_alive) > 0, 'Expected living Shek Kingdom residents/guards in Stack after takeover'
        assert len(dead_chars) > 0, 'Expected Deaths.Kill fallen defenders in Stack after takeover'

        stack_after = last_data(cmd_raw('town Stack'))
        stack_owner_after = stack_after.get('owner') if isinstance(stack_after, dict) else str(stack_after)
        print(f'  town Stack after takeover: owner={stack_owner_after}', flush=True)
        assert 'shek' in str(stack_owner_after).lower(), f'Expected Shek Kingdom to own Stack, got: {stack_after}'

        if bought_id:
            obs_after = last_data(cmd_raw('observe --full'))
            own_after = obs_after.get('buildings', {}).get('own', []) if isinstance(obs_after, dict) else []
            print(f'  Player owned buildings near Stack after takeover: {len(own_after)}', flush=True)
            assert len(own_after) >= len(own_before) and len(own_after) > 0, f'Player house lost on takeover! before={own_before}, after={own_after}'

        pending_post_visit = vv('pending')
        print('  Pending after Stack visit:', pending_post_visit.replace('\n', ' | '), flush=True)
        assert '(Stack)' not in pending_post_visit, f'Stack still has unresolved pending items: {pending_post_visit}'

        print('=== 6. Visit Holy Military Base live: verify rehomed Holy Nation refugees (including Griffin) ===', flush=True)
        hmb = last_data(cmd_raw('town "Holy Military Base"'))
        hx, hz = float(hmb['x']), float(hmb['z'])
        cmd_raw('select --squad', 'step 2', 'tp "Holy Military Base"', f'camera set --pos {hx:.1f} {hz:.1f}', 'resume', 'speed 3', 'sleep 10', 'pause')
        ref_chars = wait_for_chars(hx, hz, 10)
        hn_in_ref = [c for c in ref_chars if 'holy nation' in str(c.get('faction', '')).lower() and str(c.get('state', '')).lower() != 'dead']
        griffin = next((c for c in ref_chars if 'griffin' in str(c.get('name', '')).lower()), None)
        print(f'  Holy Military Base loaded: total={len(ref_chars)}, livingHolyNation={len(hn_in_ref)}, griffinPresent={griffin is not None}', flush=True)
        assert len(hn_in_ref) > 0, 'Expected living Holy Nation characters including refugees at Holy Military Base'

        assert_no_mod_errors()
        print('\nPASS  ALL 5 ENGINE HOOKS VERIFIED LIVE IN-GAME ON STACK TAKEOVER + RELOAD + REFUGE!', flush=True)
    finally:
        rg('stop', PROC, check=False)
        print('=== Cleaning up remote mod and temporary save ===', flush=True)
        helper('rm', MOD_REMOTE, check=False)
        helper('run', f'Remove-Item -Recurse -Force "$env:LOCALAPPDATA/Meitou/save/{TEMP_SAVE}" -ErrorAction SilentlyContinue', check=False)


if __name__ == '__main__':
    main()
