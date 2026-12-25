#!/usr/bin/env python3
"""Proof-of-concept memory-reading solver + input recorder driver for SilksongTAS.

Drives Hornet via UDP `drive-start` / `drive-step` / `drive-wait` / `drive-stop`,
reads live hero/enemy/gate/hazard state from Unity memory, navigates from room to
room, fights small mobs along the way, and exports a standalone replayable .tas file.
"""
import argparse
import json
import math
import socket
import sys
from typing import Any, Dict, List, Optional, Set, Tuple

PORT = 47774


class TasClient:
    def __init__(self, port: int = PORT, timeout: float = 20.0):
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
        text = self.send(cmd)
        return json.loads(text)

    def close(self) -> None:
        self.sock.close()


def pick_target_gate(
    gates: List[Dict[str, Any]],
    visited_scenes: Set[str],
    hero_x: float,
    hero_y: float,
    spawn_pos: Optional[Tuple[float, float]] = None,
) -> Optional[Dict[str, Any]]:
    valid = [g for g in gates if g.get("target")]
    if spawn_pos is not None:
        sx, sy = spawn_pos
        non_entry = [g for g in valid if math.hypot(g["x"] - sx, g["y"] - sy) > 6.0]
        if non_entry:
            valid = non_entry
    if not valid:
        return None
    unvisited = [g for g in valid if g["target"] not in visited_scenes]
    candidates = unvisited if unvisited else valid
    # Strongly prefer gates near Hornet's current elevation (climbing 25+ units straight up is unreachable)
    candidates.sort(key=lambda g: abs(g["y"] - hero_y) * 4.0 + abs(g["x"] - hero_x))
    return candidates[0]


def pick_enemy(
    enemies: List[Dict[str, Any]],
    hx: float,
    hy: float,
    max_dx: float = 6.5,
    max_dy: float = 3.5,
) -> Optional[Dict[str, Any]]:
    best = None
    best_dist = 1e9
    for e in enemies:
        if e.get("hp", 0) <= 0 or e.get("invuln"):
            continue
        dx = abs(e["x"] - hx)
        dy = abs(e["y"] - hy)
        if dx <= max_dx and dy <= max_dy:
            d = math.hypot(dx, dy)
            if d < best_dist:
                best_dist = d
                best = e
    return best


def run_solver(
    out_tas: str,
    checkpoint: str,
    seed: int,
    target_rooms: int,
    target_kills: int,
    max_steps: int,
) -> int:
    cli = TasClient()
    try:
        print(f"[solver] drive-start {out_tas} {seed} {checkpoint}")
        print("[solver]", cli.send(f"drive-start {out_tas} {seed} {checkpoint}"))
        print("[solver] waiting for checkpoint to become controllable...")
        state = cli.send_json("drive-wait")

        visited_scenes: Set[str] = set()
        current_scene = ""
        spawn_pos: Optional[Tuple[float, float]] = None
        known_enemies: Dict[int, Tuple[str, int]] = {}
        kills = 0
        hits = 0

        # Navigation/jump state
        jump_hold = 0
        jump_cooldown = 0
        attack_cooldown = 0
        stuck_ticks = 0
        explore_dir = "R"
        anchor_x: Optional[float] = None
        climb_jump_timer = 0
        step_size = 3  # 3 frames (0.06s) per decision for crisp combat + fast iteration

        for step in range(1, max_steps + 1):
            if state.get("inTransition") or not state.get("controllable") or state.get("hero") is None:
                state = cli.send_json("drive-wait")
                jump_hold = 0
                stuck_ticks = 0
                anchor_x = None
                continue

            scene = state["scene"]
            hero = state["hero"]
            hx, hy = hero["x"], hero["y"]
            hp = hero["hp"]

            if hero.get("dead"):
                print(f"[solver] Hornet died at frame {state['frame']} in {scene}!")
                break

            # Detect room change
            if scene != current_scene:
                current_scene = scene
                spawn_pos = (hx, hy)
                visited_scenes.add(scene)
                known_enemies.clear()
                gates = state.get("gates", [])
                enemies = state.get("enemies", [])
                # Walk away from the entry wall by default
                if gates:
                    nearest_g = min(gates, key=lambda g: math.hypot(g["x"] - hx, g["y"] - hy))
                    if math.hypot(nearest_g["x"] - hx, nearest_g["y"] - hy) < 6.0:
                        explore_dir = "L" if nearest_g["x"] >= hx else "R"
                print(
                    f"[room] entered {scene} (rooms={len(visited_scenes)}) "
                    f"pos=({hx:.2f},{hy:.2f}) hp={hp}/{hero['maxHp']} "
                    f"gates={[(g['name'], g['target'], round(g['x'],1), round(g['y'],1)) for g in gates]} "
                    f"enemies={[(e['name'], e['hp'], round(e['x'],1), round(e['y'],1)) for e in enemies]}"
                )
                for e in enemies:
                    known_enemies[e["id"]] = (e["name"], e["hp"])

            # Track enemy hits and kills
            alive_ids = set()
            for e in state.get("enemies", []):
                eid = e["id"]
                alive_ids.add(eid)
                if eid not in known_enemies:
                    known_enemies[eid] = (e["name"], e["hp"])
                else:
                    ename, prev_hp = known_enemies[eid]
                    if e["hp"] < prev_hp:
                        hits += 1
                        print(f"[hit]  {ename} hp {prev_hp} -> {e['hp']} at frame {state['frame']}")
                        known_enemies[eid] = (ename, e["hp"])
            for eid in list(known_enemies.keys()):
                if eid not in alive_ids:
                    ename, _ = known_enemies.pop(eid)
                    kills += 1
                    print(f"[kill] {ename} defeated! (total kills={kills}) at frame {state['frame']}")

            # Check PoC completion
            if len(visited_scenes) >= target_rooms and kills >= target_kills:
                print(
                    f"[solver] PoC goal reached! rooms={len(visited_scenes)} ({sorted(visited_scenes)}), "
                    f"kills={kills}, hits={hits}, hp={hp}/{hero['maxHp']}, frame={state['frame']}"
                )
                break

            # Track horizontal progress over a 2-unit window (ignores wall-jiggle / attack recoil)
            if anchor_x is not None and abs(hx - anchor_x) < 2.0:
                stuck_ticks += 1
            else:
                anchor_x = hx
                stuck_ticks = 0

            keys: List[str] = []
            enemy = pick_enemy(state.get("enemies", []), hx, hy, max_dx=10.0, max_dy=4.5)
            # If we've already reached a new room and still need kills, hunt the closest reachable enemy
            if enemy is None and len(visited_scenes) >= target_rooms and kills < target_kills:
                enemy = pick_enemy(state.get("enemies", []), hx, hy, max_dx=80.0, max_dy=12.0)
            gate = pick_target_gate(state.get("gates", []), visited_scenes, hx, hy, spawn_pos)

            if enemy is not None:
                dx = enemy["x"] - hx
                dy = enemy["y"] - hy
                dir_to_enemy = "R" if dx >= 0 else "L"
                dir_away = "L" if dx >= 0 else "R"
                facing_enemy = (dx >= 0 and hero["facingRight"]) or (dx < 0 and not hero["facingRight"])

                if dy < -0.6 and abs(dx) < 2.4 and not hero["onGround"]:
                    # Falling directly onto an enemy: steer safely to the side instead of landing on its hitbox
                    keys.append(dir_away)
                elif abs(dx) < 1.95 and abs(dy) <= 1.8:
                    # Danger zone: backstep / hop away immediately to avoid contact damage
                    keys.append(dir_away)
                    if abs(dx) < 1.55 and abs(dy) < 1.5 and hero["onGround"] and jump_cooldown == 0:
                        jump_hold = 6
                    # Only strike if already facing the enemy and safely outside overlap
                    if facing_enemy and abs(dx) >= 1.45 and attack_cooldown == 0:
                        keys.append("A")
                        attack_cooldown = 4
                elif abs(dx) <= 3.15 and abs(dy) <= 1.7:
                    # Sweet-spot needle range: turn if needed, strike without walking into the enemy, then space out
                    if not facing_enemy:
                        keys.append(dir_to_enemy)
                    if attack_cooldown == 0:
                        keys.append("A")
                        attack_cooldown = 5
                    else:
                        # Between swings, micro-backstep to maintain safe spacing
                        keys.append(dir_away)
                elif dy > 1.3 and abs(dx) < 2.2:
                    # Enemy directly above: jump + up-slash
                    if not facing_enemy:
                        keys.append(dir_to_enemy)
                    if hero["onGround"] and jump_cooldown == 0:
                        jump_hold = 8
                    if attack_cooldown == 0:
                        keys.extend(["U", "A"])
                        attack_cooldown = 4
                else:
                    # Approach enemy while staying outside contact range
                    keys.append(dir_to_enemy)
                    if (hero["touchingWall"] or dy > 1.0 or stuck_ticks >= 2) and hero["onGround"] and jump_cooldown == 0:
                        jump_hold = 10
            else:
                # Navigate toward target gate if on roughly the same elevation;
                # otherwise zig-zag explore to climb up/down toward it.
                if gate is not None and abs(gate["y"] - hy) <= 3.5 and abs(gate["x"] - hx) <= 12.0:
                    move_dir = "R" if gate["x"] >= hx else "L"
                    if stuck_ticks >= 18:
                        explore_dir = "L" if move_dir == "R" else "R"
                        move_dir = explore_dir
                        stuck_ticks = 0
                else:
                    if stuck_ticks >= 18:
                        explore_dir = "L" if explore_dir == "R" else "R"
                        stuck_ticks = 0
                    move_dir = explore_dir

                keys.append(move_dir)

                # Slash when pressing against a wall/breakable vine barrier
                if (hero["touchingWall"] or stuck_ticks >= 3) and attack_cooldown == 0:
                    keys.append("A")
                    attack_cooldown = 3

                # Jump over walls, steps, hazards, or onto overhead platforms when climbing
                want_climb = gate is not None and gate["y"] > hy + 4.0
                climb_jump_timer = climb_jump_timer + 1 if want_climb else 0
                hazard_ahead = any(
                    0 < (h["x"] - hx if move_dir == "R" else hx - h["x"]) < 2.4
                    and abs(h["y"] - hy) < 1.8
                    for h in state.get("hazards", [])
                )
                need_jump = (
                    hero["touchingWall"]
                    or hazard_ahead
                    or (stuck_ticks >= 4)
                    or (want_climb and climb_jump_timer >= 10)
                )
                if need_jump and (hero["onGround"] or stuck_ticks >= 4) and jump_cooldown == 0:
                    jump_hold = 12
                    climb_jump_timer = 0

                # Interact with door if right in front of an isDoor TransitionPoint
                if gate is not None and gate.get("isDoor") and abs(gate["x"] - hx) < 1.2 and abs(gate["y"] - hy) < 2.0:
                    keys = ["U"]

            # Apply jump hold / release cycle so Jump re-triggers cleanly
            if jump_hold > 0:
                if jump_hold < 10 and hero["vy"] <= 0:
                    jump_hold = 0
                    jump_cooldown = 2
                else:
                    if "J" not in keys:
                        keys.append("J")
                    jump_hold -= 1
                    if jump_hold == 0:
                        jump_cooldown = 2
            elif jump_cooldown > 0:
                jump_cooldown -= 1

            if attack_cooldown > 0:
                attack_cooldown -= 1

            # Use tighter 2-frame steps during close combat for crisp hitless spacing
            cur_step = 2 if (enemy is not None and abs(enemy["x"] - hx) < 4.5) else step_size
            key_spec = "+".join(dict.fromkeys(keys)) if keys else "NONE"
            state = cli.send_json(f"drive-step {cur_step} {key_spec}")

            if step % 40 == 0:
                h = state.get("hero") or {}
                print(
                    f"[step {step:4d}] frame={state['frame']} scene={state['scene']} "
                    f"pos=({h.get('x',0):.2f},{h.get('y',0):.2f}) hp={h.get('hp',0)} "
                    f"kills={kills} keys={key_spec}"
                )

        res = cli.send("drive-stop")
        print(f"[solver] drive-stop -> {res}")
        return 0
    finally:
        cli.close()


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--out", default="poc_solver.tas", help="Output .tas filename or absolute path")
    ap.add_argument("--checkpoint", default="tut01_awake", help="Starting checkpoint name")
    ap.add_argument("--seed", type=int, default=12345, help="RNG seed")
    ap.add_argument("--rooms", type=int, default=2, help="Stop after visiting at least N distinct rooms")
    ap.add_argument("--kills", type=int, default=1, help="Stop after defeating at least N enemies")
    ap.add_argument("--max-steps", type=int, default=600, help="Maximum decision steps")
    args = ap.parse_args()
    return run_solver(args.out, args.checkpoint, args.seed, args.rooms, args.kills, args.max_steps)


if __name__ == "__main__":
    sys.exit(main())
