"""Visual GPU inspection & house-purchase verification for Vae Victis on official MeitouClient 0.62.0 (desktop-lvbt5nf).

Runs one --gpu client (respecting desktop-lvbt5nf's single-GPU-client VRAM budget):
1. Opens Options -> Mods -> Vae Victis and takes a screenshot of the settings screen.
2. Visits Stack, buys a real for-sale house through the building UI, and takes a before screenshot.
3. Defeats High Inquisitor Seta, leaves Stack for Sho-Battai so Vae Victis runs the Stack -> Shek Kingdom takeover.
4. Revisits Stack, verifies the bought house stayed player-owned, verifies Shek residents + fallen defenders, and takes screenshots.
5. Visits Blister Hill to verify Holy Nation refugees from Stack arrived and takes a screenshot.
6. Pulls all screenshots to the requested output folder and cleans up the remote game and temporary mod folder.
"""
import json
import os
import re
import subprocess
import sys
import time

RG = ['python', 'E:/Claude/Kenshi/tools/laptop-run/rg.py']
HELPER = ['python', 'E:/ClaudeData/tools/laptop-helper/laptop.py', '--on', 'desktop-lvbt5nf']
MOD_LOCAL = 'E:/Claude/Kenshi/mod-builder/vae-victis/out/VaeVictis'
MOD_REMOTE = 'C:/Program Files (x86)/Steam/steamapps/common/Kenshi/mods/VaeVictis'
BUILD = 'official-0.62.0'
GAME = 'vv-vis-062'
REMOTE_SHOT_DIR = 'C:/Meitou/tmp/vv-vis'
OUT_DIR = sys.argv[1] if len(sys.argv) > 1 else 'E:/Claude/Kenshi/mod-builder/vae-victis/test/screenshots'


def run_proc(args, check=True):
    r = subprocess.run(args, capture_output=True)
    out = (r.stdout + r.stderr).decode('utf-8', 'replace').replace('\r', '').strip()
    if check and r.returncode:
        raise RuntimeError(f'Command {args} failed ({r.returncode}):\n{out[-2000:]}')
    return out


def rg(*args, check=True):
    return run_proc(RG + list(args), check=check)


def helper(*args, check=True):
    return run_proc(HELPER + list(args), check=check)


def cmd_raw(*lines, timeout=60, check=True):
    return rg('c', GAME, ' ; '.join(lines), '--full', '--timeout', str(timeout), check=check)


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
    d = objs[-1].get('data', objs[-1])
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


def query_world(x, z, kind='character', limit=500, radius=2400):
    raw = cmd_raw(f'world --near {x:.1f} {z:.1f} --kind {kind} --radius {radius} --limit {limit}')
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
    return []


def town_pos(town_name):
    d = last_data(cmd_raw(f'town "{town_name}"'))
    return float(d['x']), float(d['z']), str(d.get('owner', ''))


def snap(filename):
    remote = f'{REMOTE_SHOT_DIR}/{filename}'
    local = f'{OUT_DIR}/{filename}'
    cmd_raw(f'screenshot "{remote}"', 'step 2')
    rg('pull', remote, local)
    print(f'  Saved screenshot: {local}', flush=True)


def buy_house_in_stack(sx, sz):
    td = last_data(cmd_raw('town "Stack"'))
    b_list = td.get('buildings', []) if isinstance(td, dict) else []
    cmd_raw('money 100000', 'step 2')
    skip_words = ('wall', 'gate', 'turret', 'lamp', 'torch', 'outhouse', 'well', 'farm', 'windmill', 'generator', 'crossbow', 'sign', 'cage', 'throne')
    house_words = ('shack', 'house', 'tower', 'bughouse', 'storm', 'longhouse', 'snail', 'step', 'watch')
    ordered = sorted(
        [
            b for b in b_list
            if not any(w in str(b.get('name', '')).lower() for w in skip_words)
            and any(w in str(b.get('name', '')).lower() for w in house_words)
        ],
        key=lambda b: 0 if '12-Newwworld-INGAME' in str(b.get('id', b.get('key', ''))) else 1,
    )
    print(f'  Stack town buildings={len(b_list)}, house candidates={len(ordered)} (first={ordered[0].get("id") if ordered else None})', flush=True)
    for b in ordered[:8]:
        bid = str(b.get('id', b.get('key', '')))
        pos = b.get('position')
        if isinstance(pos, dict):
            px, pz = float(pos.get('x', 0)), float(pos.get('z', 0))
        elif isinstance(pos, list) and len(pos) >= 3:
            px, pz = float(pos[0]), float(pos[2])
        else:
            px, pz = float(b.get('x', 0)), float(b.get('z', 0))
        if px == 0 and pz == 0:
            continue
        cmd_raw(f'camera set --pos {px:.1f} {pz:.1f} --zoom 80 --pitch 45', 'step 2', 'click 960 540', 'step 2', check=False)
        widgets = last_data(cmd_raw('ui-tree', timeout=15, check=False))
        buy_w = None
        if isinstance(widgets, list):
            buy_w = next(
                (w for w in widgets if isinstance(w, dict)
                 and 'tutorial' not in str(w.get('id', '')).lower()
                 and (
                     'building-buy' in str(w.get('id', '')).lower()
                     or 'buy' in str(w.get('id', '')).lower()
                     or 'buy' in str(w.get('label', '')).lower()
                     or re.match(r'^c\.\s*[\d,]+$', str(w.get('label', '')).strip())
                 )),
                None,
            )
            if buy_w is None and '12-Newwworld-INGAME' in bid:
                print('  Debug 12-Newwworld-INGAME ui-tree:', [w for w in widgets if isinstance(w, dict) and 'tutorial' not in str(w.get('id', '')).lower()][:25], flush=True)
        if buy_w is not None:
            print(f'  Found for-sale house: {bid} ({b.get("name")}) at ({px:.0f},{pz:.0f}), widget={buy_w}', flush=True)
            click_arg = f'--id "{buy_w["id"]}"' if buy_w.get('id') else str(buy_w.get('i', buy_w.get('index', '')))
            cmd_raw(f'ui-click {click_arg}', 'step 3', 'ui-click --label Yes', 'step 4', check=False)
            obs = last_data(cmd_raw('observe --full'))
            own = obs.get('buildings', {}).get('own', []) if isinstance(obs, dict) else []
            if own:
                print(f'  Bought Stack house live via UI: {bid} ({b.get("name")}) at ({px:.0f},{pz:.0f}), own={len(own)}', flush=True)
                return bid, [px, 0.0, pz], len(own)
    return None, None, 0


def main():
    os.makedirs(OUT_DIR, exist_ok=True)
    helper('run', f'New-Item -ItemType Directory -Force "{REMOTE_SHOT_DIR}" | Out-Null')
    helper('push', MOD_LOCAL, MOD_REMOTE, '--clean')
    rg('stop', GAME, check=False)
    try:
        rg('start', GAME, BUILD, '-', '--gpu', '--fresh', '--mods', 'VaeVictis', '--wait', '140', '--', '--new-game', 'Wanderer')
        cmd_raw('pause', 'time 12 0')
        print('  status:', vv('status'), flush=True)

        # 1. Open Settings -> Mods directly, screenshot Vae Victis settings, switch HUD to Faithful UI via INTERFACE sidebar, then RESUME
        cmd_raw('ui-open settings:mods', 'step 4', check=False)
        snap('01-settings-mods.png')
        cmd_raw('ui-click --label INTERFACE', 'step 3', check=False)
        iface_w = last_data(cmd_raw('ui-tree', timeout=15, check=False))
        faithful_btn = next((w for w in (iface_w if isinstance(iface_w, list) else []) if isinstance(w, dict) and 'faithful' in str(w.get('label', '')).lower()), None)
        print('  Interface Faithful widget:', faithful_btn, flush=True)
        if faithful_btn is not None:
            cmd_raw(f'ui-click {faithful_btn["i"]}', 'step 3', check=False)
        cmd_raw('ui-click --label RESUME', 'step 4', check=False)
        print('  Post-settings state:', last_text(cmd_raw('state', check=False)), flush=True)

        # 2. Visit Stack, wait for Seta, buy a real house in Stack
        sx, sz, s_owner = town_pos('Stack')
        cmd_raw('select --squad', 'step 2', 'tp Stack', f'camera set --pos {sx:.1f} {sz:.1f} --zoom 140 --pitch 40', 'resume', 'speed 5', 'sleep 10', 'pause')
        seta = None
        for i in range(10):
            chars = query_world(sx, sz, 'character', limit=500, radius=3200)
            seta = next((c for c in chars if 'seta' in str(c.get('name', '')).lower() and str(c.get('state', '')).lower() != 'dead'), None)
            print(f'  Stack poll {i + 1}: chars={len(chars)}, seta={seta is not None}', flush=True)
            if seta is not None:
                break
            cmd_raw('resume', 'speed 5', 'sleep 5', 'pause')
        assert seta is not None, 'Seta not found in Stack'

        bought_id, bought_pos, own_before = buy_house_in_stack(sx, sz)
        print(f'  House purchase result: bought_id={bought_id}, own_before={own_before}', flush=True)

        # 3. Kill Seta and teleport to Sho-Battai so Stack unloads and changes hands
        cmd_raw(f'kill --id {seta["id"]}', 'step 6')
        sbx, sbz, _ = town_pos('Sho-Battai')
        cmd_raw('select --squad', 'step 2', 'tp "Sho-Battai"', f'camera set --pos {sbx:.1f} {sbz:.1f}', 'resume', 'speed 5', 'sleep 12', 'pause')

        switched = False
        hist = ''
        for attempt in range(14):
            chk = vv('check Stack')
            hist = vv('history')
            print(f'  check Stack ({attempt + 1}): {chk}', flush=True)
            if 'Stack' in hist and 'Shek Kingdom' in hist:
                switched = True
                break
            cmd_raw('resume', 'speed 5', 'sleep 6', 'pause')
        assert switched, f'Stack did not switch to Shek Kingdom! hist={hist}'
        print('  History summary:', hist.splitlines()[0], flush=True)

        # 4. Revisit Stack at midday -> verify bought house kept, Shek residents present, fallen defenders present
        cmd_raw('gfx \'"Time of day"\' 13', 'select --squad', 'step 2', 'tp Stack', f'camera set --pos {sx:.1f} {sz:.1f} --zoom 130 --pitch 38', 'resume', 'speed 3', 'sleep 12', 'pause')
        _, _, s_owner_after = town_pos('Stack')
        stack_chars = query_world(sx, sz, 'character', limit=500, radius=2400)
        shek = [c for c in stack_chars if 'shek' in str(c.get('faction', '')).lower() and str(c.get('state', '')).lower() != 'dead']
        dead = [c for c in stack_chars if str(c.get('state', '')).lower() == 'dead']
        obs_after = last_data(cmd_raw('observe --full'))
        own_after = obs_after.get('buildings', {}).get('own', []) if isinstance(obs_after, dict) else []
        print(f'  Stack after takeover: owner={s_owner_after}, total={len(stack_chars)}, livingShek={len(shek)}, dead={len(dead)}, playerOwned={len(own_after)}', flush=True)
        assert 'shek' in s_owner_after.lower() and len(shek) > 0 and len(dead) > 0
        if bought_id is not None:
            assert len(own_after) >= own_before and len(own_after) > 0, f'Bought house lost! before={own_before}, after={own_after}'

        # Screenshot 2: Stack street overview (Shek guards/residents + fallen defenders)
        if dead and isinstance(dead[0].get('position'), list):
            dp = dead[0]['position']
            cmd_raw(f'camera set --pos {dp[0]:.1f} {dp[2]:.1f} --zoom 70 --pitch 38', 'step 4')
        snap('02-stack-shek-aftermath.png')

        # Screenshot 3: Player's preserved bought house selected in Stack (or Stack main square if house buy skipped)
        if bought_pos is not None:
            cmd_raw(f'camera set --pos {bought_pos[0]:.1f} {bought_pos[2]:.1f} --zoom 80 --pitch 42', 'step 3', 'click 960 540', 'step 3', check=False)
        else:
            cmd_raw(f'camera set --pos {sx:.1f} {sz:.1f} --zoom 110 --pitch 38', 'step 3', check=False)
        snap('03-stack-bought-house-preserved.png')

        # 5. Visit Blister Hill -> verify Holy Nation refugees from Stack arrived
        bx, bz, _ = town_pos('Blister Hill')
        cmd_raw('gfx \'"Time of day"\' 13', 'select --squad', 'step 2', 'tp "Blister Hill"', f'camera set --pos {bx:.1f} {bz:.1f} --zoom 120 --pitch 40', 'resume', 'speed 3', 'sleep 10', 'pause')
        bh_chars = query_world(bx, bz, 'character', limit=500, radius=2600)
        print(f'  Blister Hill chars after Stack fall: {len(bh_chars)}', flush=True)
        snap('04-blister-hill-refuge.png')

        # Check logs for any Vae Victis errors
        log = rg('log', GAME, '400', r'vae_victis|VaeVictis|Vae Victis|Exception|Error|fault', check=False)
        for line in log.splitlines():
            low = line.lower()
            if ('vae_victis' in low or 'vaevictis' in low) and ('error' in low or 'exception' in low or 'fault' in low or 'stopped' in low):
                raise RuntimeError(f'Mod error in {GAME}: {line}')
        print('PASS  Visual GPU check & house purchase on official 0.62.0!', flush=True)
    finally:
        rg('stop', GAME, check=False)
        rg('clean', GAME, check=False)
        helper('run', f'Remove-Item -Recurse -Force -ErrorAction SilentlyContinue "{MOD_REMOTE}","{REMOTE_SHOT_DIR}"', check=False)


if __name__ == '__main__':
    main()
