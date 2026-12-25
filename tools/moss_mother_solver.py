#!/usr/bin/env python3
"""Memory-reading boss solver + input recorder for Mossbone Mother (Tut_03, Steel Soul).

Starts from checkpoint `pre_moss_mother` (Tut_03 right1), navigates up into the
Ruined Chapel arena, fights Mossbone Mother using live PlayMaker FSM states,
hitboxes, summons, and falling stalactite tracking, and exports `moss_mother.tas`.
"""
import argparse
import json
import math
import socket
import sys
from typing import Any, Dict, List, Optional, Tuple

PORT = 47774
ARENA_MIN_X = 46.8
ARENA_MAX_X = 66.8
ARENA_CENTER_X = 56.8


class TasClient:
    def __init__(self, port: int = PORT, timeout: float = 25.0):
        self.addr = ("127.0.0.1", port)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.settimeout(timeout)

    def send(self, cmd: str) -> str:
        self.sock.sendto(cmd.encode("utf-8"), self.addr)
        data, _ = self.sock.recvfrom(65535)
        text = data.decode("utf-8")
        if text.startswith("error:"):
            raise RuntimeError(f"SilksongTAS {cmd!r} -> {text}")
        return text

    def send_json(self, cmd: str) -> Dict[str, Any]:
        return json.loads(self.send(cmd))

    def close(self) -> None:
        self.sock.close()


def clamp_dir(hx: float, want_dir: str) -> str:
    if want_dir == "L" and hx <= ARENA_MIN_X:
        return "R"
    if want_dir == "R" and hx >= ARENA_MAX_X:
        return "L"
    return want_dir


def run_moss_mother(
    out_tas: str,
    checkpoint: str,
    seed: int,
    max_steps: int,
    abort_on_damage: bool,
) -> int:
    cli = TasClient()
    try:
        print(f"[boss-solver] drive-start {out_tas} {seed} {checkpoint}")
        print("[boss-solver]", cli.send(f"drive-start {out_tas} {seed} {checkpoint}"))
        st = cli.send_json("drive-wait")
        print(f"[boss-solver] ready in {st['scene']} pos=({st['hero']['x']:.2f},{st['hero']['y']:.2f}) hp={st['hero']['hp']}")

        # Approach phase state (Tut_03 right1 -> chapel floor)
        cleared_weak_intro = False
        boss_triggered = False
        boss_defeated = False
        last_fsm = ""
        last_boss_hp: Optional[int] = None
        last_hero_hp = st["hero"]["hp"]
        seen_fsms: List[str] = []

        jump_hold = 0
        jump_cd = 0
        atk_cd = 0
        swoop_hug_corner = False
        post_kill_steps = 0

        for step in range(1, max_steps + 1):
            if st.get("inTransition") or st.get("hero") is None:
                st = cli.send_json("drive-wait")
                continue

            h = st["hero"]
            hx, hy = h["x"], h["y"]
            hp = h["hp"]

            if hp < last_hero_hp:
                print(
                    f"[DAMAGE] frame={st['frame']} hp {last_hero_hp}->{hp} hero=({hx:.2f},{hy:.2f}) "
                    f"boss_fsm={last_fsm!r} summons={[(s['name'], round(s['x'],1), round(s['y'],1)) for s in st.get('enemies', []) if 'Mother' not in s['name'] and 'Cocoon' not in s['name'] and 42 < s['x'] < 72]} "
                    f"hazards={[(hz['name'], round(hz['x'],1), round(hz['y'],1)) for hz in st.get('hazards', []) if hz['y'] < 29.2]}"
                )
                last_hero_hp = hp
                if abort_on_damage or hp <= 1:
                    print("[boss-solver] aborting to protect Steel Soul / hitless requirement")
                    break
            elif hp > last_hero_hp:
                last_hero_hp = hp

            if h.get("dead") or hp <= 1:
                print(f"[SAFETY STOP] frame={st['frame']} hp={hp}")
                break

            enemies = st.get("enemies", [])
            boss = next((e for e in enemies if "Mother" in e["name"]), None)
            summons = [
                e for e in enemies
                if "Mother" not in e["name"] and "Cocoon" not in e["name"]
                and e["hp"] > 0 and 42.0 < e["x"] < 72.0 and e["y"] < 30.0
            ]
            hazards = [
                hz for hz in st.get("hazards", [])
                if (hz["y"] > 16.5 and hz["y"] < 29.2) or hz["vy"] < -0.5
            ]

            if boss is not None:
                fsm = boss.get("fsm", "")
                if fsm != last_fsm:
                    print(
                        f"[BOSS] frame={st['frame']} fsm={fsm!r} hp={boss['hp']} invuln={boss['invuln']} "
                        f"pos=({boss['x']:.2f},{boss['y']:.2f}) vel=({boss['vx']:.1f},{boss['vy']:.1f}) "
                        f"hero=({hx:.2f},{hy:.2f}) hp={hp}"
                    )
                    last_fsm = fsm
                    if fsm not in seen_fsms:
                        seen_fsms.append(fsm)
                if last_boss_hp is not None and boss["hp"] < last_boss_hp:
                    print(f"[HIT]  Mossbone Mother hp {last_boss_hp} -> {boss['hp']} at frame {st['frame']} (fsm={fsm!r})")
                last_boss_hp = boss["hp"]
                if fsm != "Dormant" and not boss_triggered:
                    boss_triggered = True
                    print(f"=== BOSS FIGHT STARTED at frame {st['frame']} ===")
            elif boss_triggered and not boss_defeated:
                boss_defeated = True
                print(f"=== VICTORY! Mossbone Mother defeated at frame {st['frame']} with hp={hp}/{h['maxHp']}! ===")

            if boss_defeated:
                post_kill_steps += 1
                if post_kill_steps >= 20:
                    break
                st = cli.send_json("drive-step 3 NONE")
                continue

            keys: List[str] = []
            cur_step = 3

            if not boss_triggered:
                # ---- Phase A: Deterministic climb from Tut_03 right1 into the Ruined Chapel ----
                if not cleared_weak_intro:
                    keys.append("L")
                    if st.get("accepting") and hx < 105.0:
                        cleared_weak_intro = True
                        print(f"[approach] cleared weak intro at frame={st['frame']} pos=({hx:.2f},{hy:.2f})")
                elif hy < 9.2 or (hy < 11.0 and hx < 106.5 and not h["onGround"]):
                    # Move to ceiling gap [103.5, 105.8] and jump right onto [107, 9.03]
                    if hx > 105.8 and hy < 7.0:
                        keys.append("L")
                    elif hx < 103.5 and hy < 7.0:
                        keys.append("R")
                    else:
                        if h["onGround"] and jump_cd == 0 and jump_hold == 0:
                            jump_hold = 12
                        if not h["onGround"] and hy > 6.5:
                            keys.append("R")
                elif hy < 15.8:
                    # Climb left from y=9.03 onto chapel floor y=17.57
                    keys.append("L")
                    if (h["onGround"] or h["touchingWall"]) and jump_cd == 0 and jump_hold == 0:
                        jump_hold = 12
                else:
                    # Walk left across chapel floor, slashing through the entrance barrier at x~83
                    keys.append("L")
                    if hx > 70.0 and atk_cd == 0:
                        keys.append("A")
                        atk_cd = 4
            else:
                # ---- Phase B: Mossbone Mother Hitless Combat Policy ----
                cur_step = 2
                fsm = boss.get("fsm", "") if boss else ""
                bx = boss["x"] if boss else ARENA_CENTER_X
                by = boss["y"] if boss else 23.0
                bvx = boss["vx"] if boss else 0.0
                dx = bx - hx
                dy = by - hy
                dir_to_boss = "R" if dx >= 0 else "L"
                dir_away_boss = clamp_dir(hx, "L" if dx >= 0 else "R")
                facing_boss = (dx >= 0 and h["facingRight"]) or (dx < 0 and not h["facingRight"])

                # 1. Check ALL falling stalactites & summons — pick safest horizontal direction!
                danger_xs: List[float] = []
                for hz in hazards:
                    if abs(hz["x"] - hx) < 3.0:
                        danger_xs.append(hz["x"])
                for s in summons:
                    # Any summon overhead, underneath while airborne, or right next to us on the ground
                    if (s["y"] > hy + 1.2 and abs(s["x"] - hx) < 2.8) or ((not h["onGround"]) and abs(s["x"] - hx) < 2.6) or (abs(s["x"] - hx) < 2.1 and abs(s["y"] - hy) < 1.8):
                        danger_xs.append(s["x"])

                danger_dir: Optional[str] = None
                if danger_xs:
                    # Choose L or R whichever maximizes minimum clearance from all active hazards/summons
                    all_xs = [hz["x"] for hz in hazards] + [s["x"] for s in summons]
                    def min_clear(tx: float) -> float:
                        if tx < ARENA_MIN_X or tx > ARENA_MAX_X:
                            return -10.0
                        return min((abs(tx - ox) for ox in all_xs), default=10.0)
                    danger_dir = "L" if min_clear(hx - 3.2) >= min_clear(hx + 3.2) else "R"

                # 2. Check active swoop / antic / slam states
                is_swoop_antic = "Swoop Antic" in fsm
                is_swooping = any(k in fsm for k in ("Swoop", "Charge", "Dash")) and (not is_swoop_antic) and ("Recover" not in fsm)
                is_slamming = any(k in fsm for k in ("Slam Antic", "Fly Up", "Slam Wait"))

                if is_swoop_antic:
                    # Only tuck into her corner perch if no crawler summon is sitting in that corner!
                    corner_x = ARENA_MAX_X if bx > ARENA_CENTER_X else ARENA_MIN_X
                    corner_blocked = any(abs(s["x"] - corner_x) < 6.0 for s in summons)
                    if abs(dx) < 5.5 and (bx > 63.0 or bx < 51.0) and not corner_blocked:
                        swoop_hug_corner = True
                    elif abs(dx) >= 7.0 or corner_blocked:
                        swoop_hug_corner = False
                elif not is_swooping:
                    swoop_hug_corner = False

                # Jump cleanly over an incoming swoop when mid-arena (or if a crawler blocks our corner tuck!)
                crawler_blocks_corner = any(abs(s["x"] - hx) < 2.6 for s in summons)
                if is_swooping and ((not swoop_hug_corner) or crawler_blocks_corner) and by < 20.5 and abs(dx) <= 7.5:
                    if h["onGround"] and jump_cd == 0 and jump_hold == 0:
                        jump_hold = 14

                if danger_dir is not None:
                    # Dodge sideways into the safest gap away from stalactites / crawlers
                    keys.append(danger_dir)
                elif is_swoop_antic:
                    jump_hold = 0
                    if swoop_hug_corner:
                        # Tuck all the way into the wall behind her dive
                        keys.append("R" if bx > ARENA_CENTER_X else "L")
                    else:
                        target_x = ARENA_CENTER_X + (2.5 if bx < ARENA_CENTER_X else -2.5)
                        if hx < target_x - 0.8:
                            keys.append("R")
                        elif hx > target_x + 0.8:
                            keys.append("L")
                elif is_swooping:
                    if swoop_hug_corner:
                        # Stay safely tucked in the corner behind her dive, then follow her out
                        if abs(dx) < 6.0:
                            keys.append("R" if bx > ARENA_CENTER_X else "L")
                        else:
                            if hx < ARENA_CENTER_X - 2.0:
                                keys.append("R")
                            elif hx > ARENA_CENTER_X + 2.0:
                                keys.append("L")
                    else:
                        if not h["onGround"] and hy > by + 1.4 and abs(dx) < 3.0:
                            # Free down-slash while safely above her swoop!
                            if atk_cd == 0:
                                keys.extend(["D", "A"])
                                atk_cd = 5
                        if hx < ARENA_CENTER_X - 2.0:
                            keys.append("R")
                        elif hx > ARENA_CENTER_X + 2.0:
                            keys.append("L")
                elif summons and (abs(dx) > 4.5 or by > 21.0):
                    # Clear active grounded summons safely with hitless melee spacing
                    s = min(summons, key=lambda e: abs(e["x"] - hx))
                    sdx = s["x"] - hx
                    sdy = s["y"] - hy
                    s_to = "R" if sdx >= 0 else "L"
                    s_away = clamp_dir(hx, "L" if sdx >= 0 else "R")
                    s_facing = (sdx >= 0 and h["facingRight"]) or (sdx < 0 and not h["facingRight"])
                    if abs(sdx) < 1.95 and abs(sdy) < 1.7:
                        keys.append(s_away)
                        if abs(sdx) < 1.5 and h["onGround"] and jump_cd == 0:
                            jump_hold = 8
                    elif abs(sdx) <= 3.15 and abs(sdy) <= 1.8:
                        if not s_facing:
                            keys.append(s_to)
                        if atk_cd == 0:
                            keys.append("A")
                            atk_cd = 4
                        else:
                            keys.append(s_away)
                    else:
                        keys.append(s_to)
                elif is_slamming:
                    # Stay clear of vertical slam column while keeping ready to punish
                    if abs(dx) < 4.5:
                        keys.append(dir_away_boss)
                    elif hx < ARENA_CENTER_X - 3.0:
                        keys.append("R")
                    elif hx > ARENA_CENTER_X + 3.0:
                        keys.append("L")
                elif boss is not None and not boss["invuln"]:
                    # Punish window! (Idle, Swoop Recover, Slam Recover, Anim End, Crawler Idle)
                    if by < 20.5:
                        # Boss is low (e.g. Swoop Recover): safe horizontal melee strike
                        if abs(dx) < 2.2:
                            keys.append(dir_away_boss)
                        elif abs(dx) <= 3.6:
                            if not facing_boss:
                                keys.append(dir_to_boss)
                            if atk_cd == 0:
                                keys.append("A")
                                atk_cd = 4
                            else:
                                keys.append(dir_away_boss)
                        else:
                            keys.append(dir_to_boss)
                    elif by <= 26.0:
                        # Boss is hovering (y ~ 20.5..26): get underneath and controlled short-hop up-slash!
                        if not h["onGround"] and hy >= by - 3.0:
                            jump_hold = 0
                        if abs(dx) < 3.2:
                            if h["onGround"] and jump_cd == 0 and jump_hold == 0:
                                jump_hold = 7
                            if not h["onGround"] and hy >= by - 4.7 and atk_cd == 0:
                                keys.extend(["U", "A"])
                                atk_cd = 4
                            if abs(dx) > 0.6:
                                keys.append(dir_to_boss)
                        else:
                            keys.append(dir_to_boss)
                    else:
                        # Boss up at ceiling (y > 26): stay centered ready to dodge stalactites/summons
                        if hx < ARENA_CENTER_X - 2.0:
                            keys.append("R")
                        elif hx > ARENA_CENTER_X + 2.0:
                            keys.append("L")
                else:
                    # Boss invuln / intro: position near center of arena
                    if hx < ARENA_CENTER_X - 2.0:
                        keys.append("R")
                    elif hx > ARENA_CENTER_X + 2.0:
                        keys.append("L")

            # Apply jump hold / release cycle (never cancel on frame 0 while still onGround!)
            if jump_hold > 0:
                if boss_triggered and boss is not None and (not h["onGround"]) and abs(boss["x"] - hx) < 2.8 and boss["y"] > 20.5 and hy >= boss["y"] - 3.0:
                    # Cut short-hop early so we never headbutt hovering boss
                    jump_hold = 0
                    jump_cd = 2
                elif (not h["onGround"]) and h["vy"] < -0.5:
                    # Already falling past apex: release jump early
                    jump_hold = 0
                    jump_cd = 2
                else:
                    if "J" not in keys:
                        keys.append("J")
                    jump_hold -= 1
                    if jump_hold == 0:
                        jump_cd = 2
            elif jump_cd > 0:
                jump_cd -= 1

            if atk_cd > 0:
                atk_cd -= 1

            key_spec = "+".join(dict.fromkeys(keys)) if keys else "NONE"
            st = cli.send_json(f"drive-step {cur_step} {key_spec}")

            if step % 80 == 0 and boss_triggered:
                b_hp = boss["hp"] if boss else 0
                print(
                    f"[step {step:4d}] frame={st['frame']} hero=({hx:.1f},{hy:.1f}) hp={hp} "
                    f"boss_hp={b_hp} fsm={last_fsm!r} keys={key_spec}"
                )

        print(f"[boss-solver] seen FSMs: {seen_fsms}")
        res = cli.send("drive-stop")
        print(f"[boss-solver] drive-stop -> {res}")
        return 0 if boss_defeated else 1
    finally:
        cli.close()


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--out", default="moss_mother.tas", help="Output .tas filename")
    ap.add_argument("--checkpoint", default="pre_moss_mother", help="Starting checkpoint")
    ap.add_argument("--seed", type=int, default=12345, help="RNG seed")
    ap.add_argument("--max-steps", type=int, default=2200, help="Max solver steps")
    ap.add_argument("--abort-on-damage", action="store_true", help="Abort immediately on taking any damage")
    args = ap.parse_args()
    return run_moss_mother(args.out, args.checkpoint, args.seed, args.max_steps, args.abort_on_damage)


if __name__ == "__main__":
    sys.exit(main())
