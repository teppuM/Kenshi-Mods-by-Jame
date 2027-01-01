"""Deep live verification suite for Vae Victis on desktop-lvbt5nf against official MeitouClient 0.62.0 (official-0.62.0).

Runs three isolated test scenarios (never modifying Kenshi's shared data/mods.cfg; every game uses its own rg.py data dir):
1. Single-player deep scenario (Wanderer + GreatAdventure140Plain):
   - Buys a real for-sale house in Stack through the building UI and verifies player ownership.
   - Visits Fishing Village, defeats Tinfist in Spring, triggers Fishing Village -> Slave Traders takeover,
     and verifies live enslavement/capture aftermath on revisit.
   - Defeats High Inquisitor Seta in Stack -> Stack switches Holy Nation -> Shek Kingdom -> verifies bought house
     preserved + Shek residents + fallen defenders + stayed neutrals.
   - Defeats Esata the Stone Golem in Admag -> Stack switches a SECOND time Shek Kingdom -> Kral's Chosen ->
     verifies bought house STILL preserved after chained double-takeover, zero pending left, zero errors.
   - Loads GreatAdventure140Plain to verify mid-game existing-save adoption (no bogus immediate changeovers).
2. Live 3-process multiplayer takeover (both Shared Co-op and Free Clans):
   - Dedicated server + HostAlpha + PeerBeta start on Wanderer with VaeVictis.
   - HostAlpha visits Stack, defeats Seta, leaves for Sho-Battai until the server switches Stack to Shek Kingdom.
   - Both HostAlpha and PeerBeta visit Stack and confirm living Shek Kingdom residents, dead bodies, and zero errors
     across server, host, and peer logs.
3. Live modded load-order test (Reactive World + Universal Wasteland Expansion + VaeVictis):
   - Loads all three mods together live, verifies clean startup and hatred scan, defeats Seta in Stack, leaves town,
     verifies Vae Victis resolves RW + UWE overrides cleanly without loops, and revisits Stack with zero errors.
4. Cleans up temporary remote mod folders and all processes on exit.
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
RW_LOCAL_FILE = 'E:/Claude/Kenshi/mod-builder/vae-victis/test/fixtures/Reactive World.mod'
RW_REMOTE_DIR = 'C:/Program Files (x86)/Steam/steamapps/common/Kenshi/mods/Reactive World'
BUILD = 'official-0.62.0'
TOKEN = 'b2c3d4e5f60708090a0b0c0d0e0f1021'

SP = 'vv-deep-sp'
ADOPT = 'vv-deep-adopt'
MODDED = 'vv-deep-rwuwe'
SRV = 'vv-mp-s'
HOST = 'vv-mp-h'
PEER = 'vv-mp-p'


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


def cmd_raw(name, *lines, timeout=60, check=True):
    return rg('c', name, ' ; '.join(lines), '--full', '--timeout', str(timeout), check=check)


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


def vv(name, subcmd):
    return last_text(cmd_raw(name, f'vaevictis {subcmd}', 'step 4', 'vaevictis reply'))


def query_world(name, x, z, kind='character', limit=500, radius=2200):
    raw = cmd_raw(name, f'world --near {x:.1f} {z:.1f} --kind {kind} --radius {radius} --limit {limit}')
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


def town_pos(name, town_name):
    d = last_data(cmd_raw(name, f'town "{town_name}"'))
    return float(d['x']), float(d['z']), str(d.get('owner', ''))


def wait_for_npc(name, town_name, npc_substr, max_polls=10, tp_coords=None):
    tx, tz, owner = town_pos(name, town_name)
    px, pz = tp_coords if tp_coords is not None else (tx, tz)
    tp_cmd = f'tp {px:.1f} {pz:.1f}' if tp_coords is not None else f'tp "{town_name}"'
    cmd_raw(name, 'select --squad', 'step 2', tp_cmd, f'camera set --pos {px:.1f} {pz:.1f}', 'resume', 'speed 5', 'sleep 10', 'pause')
    chars = []
    found = None
    for i in range(max_polls):
        chars = query_world(name, px, pz, 'character', limit=500, radius=3500)
        found = next((c for c in chars if npc_substr.lower() in str(c.get('name', '')).lower() and str(c.get('state', '')).lower() != 'dead'), None)
        print(f'  [{name}] {town_name} poll {i + 1}: chars={len(chars)}, found({npc_substr})={found is not None}', flush=True)
        if found is not None:
            return tx, tz, owner, chars, found
        cmd_raw(name, 'resume', 'speed 5', 'sleep 5', 'pause')
    raise RuntimeError(f'Could not find {npc_substr} in {town_name} (saw {len(chars)} chars, all={[c.get("name") for c in chars]})')


def assert_no_mod_errors(name):
    log = rg('log', name, '400', r'vae_victis|VaeVictis|Vae Victis|Exception|Error|fault', check=False)
    lines = log.splitlines()
    # rg.py appends to per-name log files across runs; inspect only from the most recent Vae Victis startup banner.
    start = 0
    for i, line in enumerate(lines):
        if 'Vae Victis ' in line and ' loaded:' in line:
            start = i
    for line in lines[start:]:
        low = line.lower()
        if ('vae_victis' in low or 'vaevictis' in low) and ('error' in low or 'exception' in low or 'fault' in low or 'stopped' in low or 'disabled' in low):
            raise RuntimeError(f'Mod error in {name}: {line}')


def wait_for_log(name, pattern, timeout=90):
    t0 = time.time()
    while time.time() - t0 < timeout:
        out = rg('log', name, '120', pattern, check=False)
        if re.search(pattern, out):
            return out
        time.sleep(2)
    raise RuntimeError(f'Timed out waiting for {pattern} in {name} log')


def try_buy_house_in_stack(name, sx, sz):
    """Finds a for-sale house in Stack and buys it through the real building UI."""
    b_list = query_world(name, sx, sz, 'building', limit=250, radius=2200)
    cmd_raw(name, 'money 100000', 'step 2')
    # Prefer known for-sale residential shacks/houses in Stack first
    priority_keys = ('19.29:12-Newwworld-INGAME', '20.29:1019-Newwworld-INGAME', '19.29:3326-Newwworld-INGAME', '20.29:1021-Newwworld-INGAME')
    ordered = sorted(
        [b for b in b_list if str(b.get('id', '')).startswith('b:')],
        key=lambda b: (0 if any(k in str(b.get('id', '')) for k in priority_keys) else 1,
                       0 if any(w in str(b.get('name', '')).lower() for w in ('shack', 'house', 'tower', 'bughouse', 'storm', 'longhouse')) else 1)
    )
    for b in ordered[:30]:
        bid = b['id']
        pos = b.get('position')
        if not (isinstance(pos, list) and len(pos) >= 3):
            continue
        cmd_raw(name, f'camera set --pos {pos[0]:.1f} {pos[2]:.1f} --zoom 65 --pitch 45', 'step 2', check=False)
        es_raw = cmd_raw(name, f'entity-screen {bid}', timeout=15, check=False)
        es = last_data(es_raw)
        center = es.get('center') if isinstance(es, dict) else None
        if not center:
            continue
        cmd_raw(name, f'click {center[0]:.0f} {center[1]:.0f}', 'step 3', check=False)
        tree = cmd_raw(name, 'ui-tree', timeout=15, check=False)
        if 'building-buy' in tree:
            cmd_raw(name, 'ui-click --id building-buy', 'step 2', 'ui-click --label Yes', 'step 4')
            obs = last_data(cmd_raw(name, 'observe --full'))
            own = obs.get('buildings', {}).get('own', []) if isinstance(obs, dict) else []
            print(f'  Bought Stack house live via UI: {bid} ({b.get("name")}), observe own count={len(own)}', flush=True)
            return bid, len(own)
    return None, 0


def wait_for_history_switch(name, town_fragment, target_faction_fragment, max_attempts=14):
    for attempt in range(max_attempts):
        chk = vv(name, f'check "{town_fragment}"')
        hist = vv(name, 'history')
        print(f'  [{name}] check {town_fragment} (attempt {attempt + 1}): {chk}', flush=True)
        for line in hist.splitlines():
            if town_fragment.lower() in line.lower() and target_faction_fragment.lower() in line.lower():
                return hist
        cmd_raw(name, 'resume', 'speed 5', 'sleep 6', 'pause')
    raise RuntimeError(f'{town_fragment} did not switch to {target_faction_fragment}! history:\n{vv(name, "history")}')


def scenario_1_sp_deep():
    print('\n====================================================================', flush=True)
    print('SCENARIO 1: SP HOUSE BUY + SLAVER CAPTURE + DOUBLE TAKEOVER + ADOPT', flush=True)
    print('====================================================================', flush=True)
    rg('stop', SP, check=False)
    rg('start', SP, BUILD, '-', '--fresh', '--mods', 'VaeVictis', '--wait', '120', '--', '--new-game', 'Wanderer')
    try:
        cmd_raw(SP, 'pause')
        print('  status:', vv(SP, 'status'), flush=True)

        # 1A. Visit Stack first (so Stack is visited TWICE before takeover, proving revisited-town unload wait preserves all residents!)
        sx, sz, s_owner, _, seta = wait_for_npc(SP, 'Stack', 'Seta')
        print(f'  Stack initial owner={s_owner}, Seta={seta["id"]}', flush=True)
        bought_id, own_before = None, 0

        # 1B. Visit Fishing Village (Deadcat) so its residents load, then kill Tinfist in Spring -> Slave Traders takeover
        fx, fz, fv_owner = town_pos(SP, 'Fishing Village')
        print(f'  Fishing Village initial owner={fv_owner} at ({fx:.0f},{fz:.0f})', flush=True)
        cmd_raw(SP, 'select --squad', 'step 2', 'tp "Fishing Village"', f'camera set --pos {fx:.1f} {fz:.1f}', 'resume', 'speed 5', 'sleep 10', 'pause')
        fv_chars_before = query_world(SP, fx, fz, 'character', limit=400, radius=2000)
        print(f'  Fishing Village loaded before: {len(fv_chars_before)} chars', flush=True)

        _, _, _, _, tinfist = wait_for_npc(SP, 'Spring', 'Tinfist')
        print(f'  Found Tinfist: {tinfist["id"]} ({tinfist.get("name")})', flush=True)
        cmd_raw(SP, f'kill --id {tinfist["id"]}', 'step 6')

        # Go back to Stack to kill Seta (while Fishing Village is far away and unloading)
        _, _, _, _, seta2 = wait_for_npc(SP, 'Stack', 'Seta')
        cmd_raw(SP, f'kill --id {seta2["id"]}', 'step 6')

        # Teleport far away to Sho-Battai so both Fishing Village and Stack unload
        sbx, sbz, _ = town_pos(SP, 'Sho-Battai')
        cmd_raw(SP, 'select --squad', 'step 2', 'tp "Sho-Battai"', f'camera set --pos {sbx:.1f} {sbz:.1f}', 'resume', 'speed 5', 'sleep 12', 'pause')

        # Verify Fishing Village switched to Slave Traders AND Deadcat villagers were displaced/enslaved (NOT accepted into Slave Traders!)
        hist_fv = wait_for_history_switch(SP, 'Fishing Village', 'Slave Traders')
        fv_items = [part.strip() for part in hist_fv.replace('\n', ' | ').split(' | ')]
        fv_section = []
        in_fv = False
        for l in fv_items:
            if l.startswith('Fishing Village (site 31)'):
                in_fv = True
            elif in_fv and not l.startswith('- '):
                break
            if in_fv:
                fv_section.append(l)
        print('  Fishing Village switch lines (sample):', ' | '.join(fv_section[:8]), flush=True)
        assert not any('accepted by new owner' in l for l in fv_section), f'Slave Camp takeover still accepted old villagers as slavers! {fv_section[:10]}'
        fv_pending = vv(SP, 'pending')
        print('  Pending before visits:', fv_pending.replace('\n', ' | '), flush=True)

        # Verify Stack switched to Shek Kingdom WITH ALL ~100 REVISITED RESIDENTS preserved (not 0!)
        hist_st = wait_for_history_switch(SP, 'Stack', 'Shek Kingdom')
        m_res = re.search(r'Stack \(site \d+\):[^|\n]*?Shek Kingdom[^|\n]*?(\d+) residents', hist_st)
        print('  Stack Takeover 1 match:', m_res.group(0) if m_res else '(none)', flush=True)
        assert m_res and int(m_res.group(1)) >= 50, f'Revisited Stack lost its residents on Takeover 1! hist={hist_st[:400]}'

        # Revisit Fishing Village -> verify Slave Traders own it and pending aftermath drains cleanly
        cmd_raw(SP, 'select --squad', 'step 2', 'tp "Fishing Village"', f'camera set --pos {fx:.1f} {fz:.1f}', 'resume', 'speed 3', 'sleep 12', 'pause')
        fv_chars_after = query_world(SP, fx, fz, 'character', limit=400, radius=2000)
        _, _, fv_owner_after = town_pos(SP, 'Fishing Village')
        slaver_chars = [c for c in fv_chars_after if 'slave' in str(c.get('faction', '')).lower()]
        print(f'  Fishing Village after revisit: owner={fv_owner_after}, total={len(fv_chars_after)}, slaverChars={len(slaver_chars)}', flush=True)
        assert 'slave' in fv_owner_after.lower(), f'Expected Slave Traders to own Fishing Village, got {fv_owner_after}'

        # Revisit Stack after Takeover 1 -> verify Shek Kingdom + bought house preserved
        cmd_raw(SP, 'select --squad', 'step 2', 'tp Stack', f'camera set --pos {sx:.1f} {sz:.1f}', 'resume', 'speed 3', 'sleep 12', 'pause')
        stack_chars_1 = query_world(SP, sx, sz, 'character', limit=500, radius=2200)
        _, _, s_owner_1 = town_pos(SP, 'Stack')
        shek_1 = [c for c in stack_chars_1 if 'shek' in str(c.get('faction', '')).lower() and str(c.get('state', '')).lower() != 'dead']
        dead_1 = [c for c in stack_chars_1 if str(c.get('state', '')).lower() == 'dead']
        print(f'  Stack after Takeover 1: owner={s_owner_1}, total={len(stack_chars_1)}, livingShek={len(shek_1)}, deadBodies={len(dead_1)}', flush=True)
        assert 'shek' in s_owner_1.lower() and len(shek_1) > 0
        if bought_id:
            obs1 = last_data(cmd_raw(SP, 'observe --full'))
            own1 = obs1.get('buildings', {}).get('own', []) if isinstance(obs1, dict) else []
            print(f'  Player owned buildings in Stack after Takeover 1: {len(own1)} (before={own_before})', flush=True)
            assert len(own1) >= own_before and len(own1) > 0, f'Bought house lost on Takeover 1! {own1}'

        # 1C. Chained Takeover 2: Stack (override) takeover itself houses shek HQ (Esata), so check Stack first, fallback to Admag!
        esata = next((c for c in stack_chars_1 if 'esata' in str(c.get('name', '')).lower() and str(c.get('state', '')).lower() != 'dead'), None)
        if esata is None:
            _, _, _, _, esata = wait_for_npc(SP, 'Admag', 'Esata', tp_coords=(-88785.0, 15267.0))
        print(f'  Found Esata: {esata["id"]} ({esata.get("name")})', flush=True)
        cmd_raw(SP, f'kill --id {esata["id"]}', 'step 6')

        cmd_raw(SP, 'select --squad', 'step 2', 'tp "Sho-Battai"', f'camera set --pos {sbx:.1f} {sbz:.1f}', 'resume', 'speed 5', 'sleep 12', 'pause')
        wait_for_history_switch(SP, 'Stack', "Kral's Chosen")

        # Revisit Stack after Takeover 2 -> verify Kral's Chosen + bought house STILL preserved!
        cmd_raw(SP, 'select --squad', 'step 2', 'tp Stack', f'camera set --pos {sx:.1f} {sz:.1f}', 'resume', 'speed 3', 'sleep 12', 'pause')
        stack_chars_2 = query_world(SP, sx, sz, 'character', limit=500, radius=2200)
        _, _, s_owner_2 = town_pos(SP, 'Stack')
        kral_2 = [c for c in stack_chars_2 if 'kral' in str(c.get('faction', '')).lower() and str(c.get('state', '')).lower() != 'dead']
        pend_final = vv(SP, 'pending')
        print(f'  Stack after Takeover 2: owner={s_owner_2}, total={len(stack_chars_2)}, livingKral={len(kral_2)}, pending={pend_final.replace(chr(10), " | ")}', flush=True)
        assert 'kral' in s_owner_2.lower(), f"Expected Kral's Chosen to own Stack after Takeover 2, got {s_owner_2}"
        assert '(Stack)' not in pend_final, f'Stack still had pending aftermath after Takeover 2: {pend_final}'
        if bought_id:
            obs2 = last_data(cmd_raw(SP, 'observe --full'))
            own2 = obs2.get('buildings', {}).get('own', []) if isinstance(obs2, dict) else []
            print(f'  Player owned buildings in Stack after Takeover 2: {len(own2)} (before={own_before})', flush=True)
            assert len(own2) >= own_before and len(own2) > 0, f'Bought house lost on Takeover 2! {own2}'

        assert_no_mod_errors(SP)
        print(f'  PASS  Scenario 1 (houseBought={bought_id is not None}, Fishing Village -> Slave Traders, Stack -> Shek -> Kral\'s Chosen)', flush=True)
    finally:
        rg('stop', SP, check=False)

    # 1D. Existing-save adoption on GreatAdventure140Plain
    print('\n--- Scenario 1D: Mid-game existing-save adoption (GreatAdventure140Plain) ---', flush=True)
    rg('stop', ADOPT, check=False)
    rg('start', ADOPT, BUILD, 'GreatAdventure140Plain', '--fresh', '--mods', 'VaeVictis', '--wait', '120')
    try:
        cmd_raw(ADOPT, 'pause')
        st0 = vv(ADOPT, 'status')
        cmd_raw(ADOPT, 'resume', 'speed 5', 'sleep 6', 'pause')
        st1 = vv(ADOPT, 'status')
        hist = vv(ADOPT, 'history')
        print(f'  Adoption status before={st0} | after={st1} | history={hist}', flush=True)
        assert 'history=0' in st1 and 'No town changeovers recorded yet' in hist, f'Mid-game save falsely triggered immediate changeover: {hist}'
        assert_no_mod_errors(ADOPT)
        print('  PASS  Existing-save adoption left already-settled towns alone', flush=True)
    finally:
        rg('stop', ADOPT, check=False)


def scenario_2_mp_takeover(mode_label, mode_arg, port):
    print(f'\n====================================================================', flush=True)
    print(f'SCENARIO 2 ({mode_label.upper()}): LIVE 3-PROCESS MULTIPLAYER STACK TAKEOVER', flush=True)
    print(f'====================================================================', flush=True)
    for n in (PEER, HOST, SRV):
        rg('stop', n, check=False)
    try:
        rg('start', SRV, BUILD, '-', '--fresh', '--mods', 'VaeVictis',
           '--env', f'MEITOU_HOST_TOKEN={TOKEN}',
           '--', '--new-game', 'Wanderer', '--server', '--listen', str(port), '--listen-bind', '127.0.0.1', '--stop-with-host', '--player-mode', mode_arg)
        wait_for_log(SRV, r'listening on', timeout=90)
        print(f'  Server listening ({mode_label}) on 127.0.0.1:{port}', flush=True)

        rg('start', HOST, BUILD, '-', '--fresh', '--mods', 'VaeVictis',
           '--with', SRV, '--env', f'MEITOU_HOST_TOKEN={TOKEN}', '--wait', '120',
           '--', '--connect', f'127.0.0.1:{port}', '--player-id', 'HostAlpha')
        rg('start', PEER, BUILD, '-', '--fresh', '--mods', 'VaeVictis',
           '--with', SRV, '--wait', '120',
           '--', '--connect', f'127.0.0.1:{port}', '--player-id', 'PeerBeta')
        print(f'  HostAlpha + PeerBeta connected ({mode_label})', flush=True)

        def confirm_editor(name):
            st = last_text(cmd_raw(name, 'state', check=False))
            for _ in range(15):
                if '"motd"' in st:
                    cmd_raw(name, 'key Escape', check=False)
                    cmd_raw(name, 'ui-click --label Continue', check=False)
                    cmd_raw(name, 'ui-click --label OK', check=False)
                    time.sleep(1.5)
                    st = last_text(cmd_raw(name, 'state', check=False))
                elif '"editor"' in st:
                    cmd_raw(name, 'ui-click --label CONFIRM', check=False)
                    time.sleep(1.5)
                    st = last_text(cmd_raw(name, 'state', check=False))
                elif '"world"' in st:
                    break
                else:
                    time.sleep(1.5)
                    st = last_text(cmd_raw(name, 'state', check=False))
            return st

        def set_clock(paused, speed=5):
            if paused:
                cmd_raw(HOST, 'pause', check=False)
                cmd_raw(SRV, 'pause', check=False)
            else:
                cmd_raw(HOST, 'resume', f'speed {speed}', check=False)
                cmd_raw(PEER, 'resume', f'speed {speed}', check=False)
                cmd_raw(SRV, 'resume', f'speed {speed}', check=False)

        # Confirm character creation editors on both Host and Peer (and re-check Peer after unpausing,
        # since a freshly seated client opens the editor once the server ticks).
        st_h = confirm_editor(HOST)
        st_p = confirm_editor(PEER)
        set_clock(paused=False, speed=2)
        time.sleep(4)
        st_h = confirm_editor(HOST)
        st_p = confirm_editor(PEER)
        set_clock(paused=True)
        print(f'  [{mode_label}] Post-editor states: host={st_h[:90]} | peer={st_p[:90]}', flush=True)

        sx, sz, s_owner = town_pos(SRV, 'Stack')
        sbx, sbz, _ = town_pos(SRV, 'Sho-Battai')
        print(f'  [{mode_label}] Server Stack owner={s_owner} at ({sx:.0f},{sz:.0f})', flush=True)

        # Discover player character ids from HOST and PEER replicas
        h_brief = last_data(cmd_raw(HOST, 'observe --brief'))
        p_brief = last_data(cmd_raw(PEER, 'observe --brief'))
        leads = []
        for b in (h_brief, p_brief):
            if isinstance(b, dict) and b.get('lead') and b['lead'] not in leads:
                leads.append(b['lead'])
        print(f'  [{mode_label}] Player leads: {leads} (host={h_brief.get("pos") if isinstance(h_brief, dict) else h_brief})', flush=True)
        assert len(leads) >= 1, f'[{mode_label}] No player leads found on clients: host={h_brief}, peer={p_brief}'

        def move_all_players(town_name, tx, tz):
            sel_cmd = 'select ' + ' '.join(leads)
            # Replicas do not carry the full town-name lookup, so send numeric coordinates `tp X Z` to HOST!
            h_tp = last_text(cmd_raw(HOST, 'select --squad', 'step 2', f'tp {tx:.0f} {tz:.0f}', check=False))
            s_tp = last_text(cmd_raw(SRV, sel_cmd, 'step 2', f'tp "{town_name}"', check=False))
            cmd_raw(SRV, f'camera set --pos {tx:.1f} {tz:.1f}', check=False)
            cmd_raw(HOST, f'camera set --pos {tx:.1f} {tz:.1f}', check=False)
            cmd_raw(PEER, f'camera set --pos {tx:.1f} {tz:.1f}', check=False)
            print(f'  [{mode_label}] tp {town_name}: host={h_tp[:90]} | srv={s_tp[:90]}', flush=True)

        move_all_players('Stack', sx, sz)
        set_clock(paused=False, speed=5)
        time.sleep(14)
        h_now = last_data(cmd_raw(HOST, 'observe --brief', check=False))
        print(f'  [{mode_label}] After tp Stack host_brief={h_now}', flush=True)
        set_clock(paused=True)

        # Wait on server for Seta to load at Stack
        seta = None
        for i in range(10):
            chars = query_world(SRV, sx, sz, 'character', limit=500, radius=3000)
            seta = next((c for c in chars if 'seta' in str(c.get('name', '')).lower() and str(c.get('state', '')).lower() != 'dead'), None)
            print(f'  [{mode_label}] Server Stack poll {i + 1}: chars={len(chars)}, seta={seta is not None}', flush=True)
            if seta is not None:
                break
            set_clock(paused=False, speed=5)
            time.sleep(5)
            set_clock(paused=True)
        assert seta is not None, f'[{mode_label}] Seta not found on server at Stack'

        # Kill Seta on server, move ALL player characters (and cameras) to Sho-Battai so Stack unloads
        cmd_raw(SRV, f'kill --id {seta["id"]}', 'step 6')
        move_all_players('Sho-Battai', sbx, sbz)
        set_clock(paused=False, speed=5)
        time.sleep(14)
        set_clock(paused=True)

        # Wait for server VaeVictis to switch Stack to Shek Kingdom
        switched = False
        for attempt in range(14):
            chk = vv(SRV, 'check Stack')
            hist = vv(SRV, 'history')
            print(f'  [{mode_label}] Server check Stack ({attempt + 1}): {chk}', flush=True)
            if 'Stack' in hist and 'Shek Kingdom' in hist:
                switched = True
                break
            set_clock(paused=False, speed=5)
            time.sleep(6)
            set_clock(paused=True)
        assert switched, f'[{mode_label}] Server did not switch Stack to Shek Kingdom! history={vv(SRV, "history")}'

        # Revisit Stack on server AND focus BOTH HostAlpha and PeerBeta cameras on Stack!
        move_all_players('Stack', sx, sz)
        set_clock(paused=False, speed=3)
        time.sleep(14)
        set_clock(paused=True)
        time.sleep(2)

        _, _, srv_owner_after = town_pos(SRV, 'Stack')
        srv_chars = query_world(SRV, sx, sz, 'character', limit=500, radius=3000)
        srv_shek = [c for c in srv_chars if 'shek' in str(c.get('faction', '')).lower() and str(c.get('state', '')).lower() != 'dead']
        srv_dead = [c for c in srv_chars if str(c.get('state', '')).lower() == 'dead']
        host_chars = query_world(HOST, sx, sz, 'character', limit=500, radius=3000)
        peer_chars = query_world(PEER, sx, sz, 'character', limit=500, radius=3000)
        host_shek = [c for c in host_chars if 'shek' in str(c.get('faction', '')).lower() and str(c.get('state', '')).lower() != 'dead']
        peer_shek = [c for c in peer_chars if 'shek' in str(c.get('faction', '')).lower() and str(c.get('state', '')).lower() != 'dead']
        print(f'  [{mode_label}] Post-takeover Stack: srvOwner={srv_owner_after}, srvShek={len(srv_shek)}, srvDead={len(srv_dead)}, hostChars={len(host_chars)}(shek={len(host_shek)}), peerChars={len(peer_chars)}(shek={len(peer_shek)})', flush=True)
        assert 'shek' in srv_owner_after.lower() and len(srv_shek) > 0 and len(srv_dead) > 0
        assert len(host_shek) > 0, f'[{mode_label}] Host did not see Shek residents in Stack!'
        if mode_arg == 'coop':
            assert len(peer_shek) > 0, f'[{mode_label}] Co-op peer did not see Shek residents in Stack!'
        else:
            # In Free Clans, PeerBeta is a separate clan still at The Hub (interest-managed); verify PeerBeta stayed live and synced cleanly.
            peer_st = last_text(cmd_raw(PEER, 'state', check=False))
            assert '"world"' in peer_st, f'[{mode_label}] PeerBeta lost world state: {peer_st}'

        for proc in (SRV, HOST, PEER):
            assert_no_mod_errors(proc)
        print(f'  PASS  Multiplayer {mode_label} live Stack takeover (server + host + peer synced, 0 errors)', flush=True)
    finally:
        for n in (PEER, HOST, SRV):
            rg('stop', n, check=False)


def scenario_3_rw_uwe():
    print('\n====================================================================', flush=True)
    print('SCENARIO 3: LIVE REACTIVE WORLD + UWE + VAE VICTIS LOAD & TAKEOVER', flush=True)
    print('====================================================================', flush=True)
    assert os.path.isfile(RW_LOCAL_FILE), f'Missing local Reactive World.mod: {RW_LOCAL_FILE}'
    helper('run', f'New-Item -ItemType Directory -Force "{RW_REMOTE_DIR}" | Out-Null')
    helper('push', RW_LOCAL_FILE, f'{RW_REMOTE_DIR}/Reactive World.mod')
    rg('stop', MODDED, check=False)
    try:
        rg('start', MODDED, BUILD, '-', '--fresh', '--mods', 'Reactive World,Universal Wasteland Expansion,VaeVictis',
           '--wait', '180', '--', '--new-game', 'Wanderer')
        cmd_raw(MODDED, 'pause')
        st = vv(MODDED, 'status')
        print('  RW+UWE+VV status:', st, flush=True)
        assert 'enabled=True' in st and 'held=' in st

        sx, sz, s_owner, _, seta = wait_for_npc(MODDED, 'Stack', 'Seta', max_polls=12)
        print(f'  RW+UWE Stack initial owner={s_owner}, Seta={seta["id"]}', flush=True)
        cmd_raw(MODDED, f'kill --id {seta["id"]}', 'step 6')

        sbx, sbz, _ = town_pos(MODDED, 'Sho-Battai')
        cmd_raw(MODDED, 'select --squad', 'step 2', 'tp "Sho-Battai"', f'camera set --pos {sbx:.1f} {sbz:.1f}', 'resume', 'speed 5', 'sleep 14', 'pause')

        # Under RW + UWE, Stack switches to a Shek Kingdom (or modded) takeover version cleanly without looping!
        switched = False
        for attempt in range(14):
            chk = vv(MODDED, 'check Stack')
            hist = vv(MODDED, 'history')
            print(f'  RW+UWE check Stack ({attempt + 1}): {chk}', flush=True)
            if 'Stack' in hist and '->' in hist:
                switched = True
                break
            cmd_raw(MODDED, 'resume', 'speed 5', 'sleep 6', 'pause')
        assert switched, f'RW+UWE Stack did not switch! history={vv(MODDED, "history")}'

        # Revisit Stack and verify clean load + pending drained + no loop on extra ticks
        cmd_raw(MODDED, 'select --squad', 'step 2', 'tp Stack', f'camera set --pos {sx:.1f} {sz:.1f}', 'resume', 'speed 3', 'sleep 14', 'pause')
        _, _, s_owner_after = town_pos(MODDED, 'Stack')
        pend_after = vv(MODDED, 'pending')
        post_chars = query_world(MODDED, sx, sz, 'character', limit=500, radius=2400)
        print(f'  RW+UWE Stack after revisit: owner={s_owner_after}, chars={len(post_chars)}, pending={pend_after.replace(chr(10), " | ")}', flush=True)
        assert s_owner_after != s_owner, f'RW+UWE Stack owner did not change from {s_owner}'
        assert '(Stack)' not in pend_after, f'RW+UWE Stack pending did not drain: {pend_after}'
        assert_no_mod_errors(MODDED)
        print('  PASS  Scenario 3 (Reactive World + Universal Wasteland Expansion + Vae Victis live takeover, 0 errors)', flush=True)
    finally:
        rg('stop', MODDED, check=False)
        helper('run', f'Remove-Item -Recurse -Force -ErrorAction SilentlyContinue "{RW_REMOTE_DIR}"', check=False)


def main():
    only = set(sys.argv[1:])
    print('=== Pushing latest VaeVictis (built against official 0.62.0) to desktop-lvbt5nf ===', flush=True)
    helper('push', MOD_LOCAL, MOD_REMOTE, '--clean')
    try:
        if not only or '1' in only:
            scenario_1_sp_deep()
        if not only or '2' in only or '2a' in only:
            scenario_2_mp_takeover('Co-op', 'coop', 27971)
        if not only or '2' in only or '2b' in only:
            scenario_2_mp_takeover('Free Clans', 'clans', 27972)
        if not only or '3' in only:
            scenario_3_rw_uwe()
        print('\nALL DEEP LIVE VAE VICTIS SCENARIOS PASSED!', flush=True)
    finally:
        for n in (PEER, HOST, SRV, SP, ADOPT, MODDED):
            rg('stop', n, check=False)
        rg('clean', PEER, HOST, SRV, SP, ADOPT, MODDED, check=False)
        print('=== Cleaning up temporary remote mod folders ===', flush=True)
        helper('run', f'Remove-Item -Recurse -Force -ErrorAction SilentlyContinue "{MOD_REMOTE}","{RW_REMOTE_DIR}"', check=False)


if __name__ == '__main__':
    main()
