using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace SilksongTAS
{
    /// <summary>
    /// Reads live Unity memory (hero, enemies, transition gates, hazards, and room terrain colliders)
    /// and serializes compact JSON for external solvers via UDP.
    /// </summary>
    internal static class WorldState
    {
        public static string CaptureStateJson(int frame)
        {
            var gm = GameManager._instance;
            var hero = HeroController.instance;
            var sb = new StringBuilder(2048);

            sb.Append('{');
            sb.Append("\"frame\":").Append(frame);
            sb.Append(",\"scene\":").Append(JStr(gm?.sceneName ?? ""));
            sb.Append(",\"gameState\":").Append(JStr(gm != null ? gm.GameState.ToString() : ""));
            sb.Append(",\"inTransition\":").Append(gm != null && gm.IsInSceneTransition ? "true" : "false");
            sb.Append(",\"accepting\":").Append(hero != null && hero.acceptingInput ? "true" : "false");
            sb.Append(",\"controllable\":").Append(TasRunner.HeroControllable() ? "true" : "false");

            Vector3 heroPos = Vector3.zero;
            sb.Append(",\"hero\":");
            if (hero != null)
            {
                var body = hero.Body;
                heroPos = body != null ? (Vector3)body.position : hero.transform.position;
                var v = body != null ? body.linearVelocity : Vector2.zero;
                var cs = hero.cState;
                var pd = hero.playerData;

                sb.Append('{');
                sb.Append("\"x\":").Append(F(heroPos.x));
                sb.Append(",\"y\":").Append(F(heroPos.y));
                sb.Append(",\"vx\":").Append(F(v.x));
                sb.Append(",\"vy\":").Append(F(v.y));
                sb.Append(",\"hp\":").Append(pd != null ? pd.health : 0);
                sb.Append(",\"maxHp\":").Append(pd != null ? pd.maxHealth : 0);
                sb.Append(",\"silk\":").Append(pd != null ? pd.silk : 0);
                sb.Append(",\"facingRight\":").Append(cs != null && cs.facingRight ? "true" : "false");
                sb.Append(",\"onGround\":").Append(cs != null && cs.onGround ? "true" : "false");
                sb.Append(",\"touchingWall\":").Append(cs != null && cs.touchingWall ? "true" : "false");
                sb.Append(",\"wallSliding\":").Append(cs != null && cs.wallSliding ? "true" : "false");
                sb.Append(",\"jumping\":").Append(cs != null && cs.jumping ? "true" : "false");
                sb.Append(",\"attacking\":").Append(cs != null && cs.attacking ? "true" : "false");
                sb.Append(",\"dashing\":").Append(cs != null && cs.dashing ? "true" : "false");
                sb.Append(",\"invuln\":").Append(cs != null && cs.invulnerable ? "true" : "false");
                sb.Append(",\"dead\":").Append(cs != null && cs.dead ? "true" : "false");
                sb.Append('}');
            }
            else
            {
                sb.Append("null");
            }

            // Transition gates in current scene
            sb.Append(",\"gates\":[");
            bool first = true;
            var gates = UnityEngine.Object.FindObjectsByType<TransitionPoint>(FindObjectsSortMode.None);
            foreach (var g in gates)
            {
                if (g == null || !g.isActiveAndEnabled) continue;
                var b = GetBounds(g.gameObject);
                if (!first) sb.Append(',');
                first = false;
                sb.Append('{');
                sb.Append("\"name\":").Append(JStr(g.name));
                sb.Append(",\"target\":").Append(JStr(g.targetScene ?? ""));
                sb.Append(",\"entry\":").Append(JStr(g.entryPoint ?? ""));
                sb.Append(",\"isDoor\":").Append(g.isADoor ? "true" : "false");
                sb.Append(",\"x\":").Append(F(b.center.x));
                sb.Append(",\"y\":").Append(F(b.center.y));
                sb.Append(",\"w\":").Append(F(b.size.x));
                sb.Append(",\"h\":").Append(F(b.size.y));
                sb.Append('}');
            }
            sb.Append(']');

            // Active enemies (HealthManager)
            sb.Append(",\"enemies\":[");
            first = true;
            var enemies = UnityEngine.Object.FindObjectsByType<HealthManager>(FindObjectsSortMode.None);
            foreach (var e in enemies)
            {
                if (e == null || !e.isActiveAndEnabled || e.isDead || e.hp <= 0) continue;
                var b = GetBounds(e.gameObject);
                var rb = e.GetComponent<Rigidbody2D>();
                var ev = rb != null ? rb.linearVelocity : Vector2.zero;
                string fsmState = GetPrimaryFsmState(e.gameObject);
                if (!first) sb.Append(',');
                first = false;
                sb.Append('{');
                sb.Append("\"id\":").Append(e.GetInstanceID());
                sb.Append(",\"name\":").Append(JStr(e.gameObject.name));
                sb.Append(",\"hp\":").Append(e.hp);
                sb.Append(",\"invuln\":").Append(e.IsInvincible ? "true" : "false");
                sb.Append(",\"fsm\":").Append(JStr(fsmState));
                sb.Append(",\"x\":").Append(F(b.center.x));
                sb.Append(",\"y\":").Append(F(b.center.y));
                sb.Append(",\"w\":").Append(F(b.size.x));
                sb.Append(",\"h\":").Append(F(b.size.y));
                sb.Append(",\"vx\":").Append(F(ev.x));
                sb.Append(",\"vy\":").Append(F(ev.y));
                sb.Append('}');
            }
            sb.Append(']');

            // Nearby hazards (DamageHero without HealthManager)
            sb.Append(",\"hazards\":[");
            first = true;
            if (hero != null)
            {
                var hazards = UnityEngine.Object.FindObjectsByType<DamageHero>(FindObjectsSortMode.None);
                foreach (var h in hazards)
                {
                    if (h == null || !h.isActiveAndEnabled || h.damageDealt <= 0) continue;
                    if (h.GetComponent<HealthManager>() != null || h.GetComponentInParent<HealthManager>() != null) continue;
                    var b = GetBounds(h.gameObject);
                    if (Mathf.Abs(b.center.x - heroPos.x) > 26f || Mathf.Abs(b.center.y - heroPos.y) > 20f) continue;
                    var hrb = h.GetComponent<Rigidbody2D>() ?? h.GetComponentInParent<Rigidbody2D>();
                    var hv = hrb != null ? hrb.linearVelocity : Vector2.zero;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('{');
                    sb.Append("\"name\":").Append(JStr(h.gameObject.name));
                    sb.Append(",\"x\":").Append(F(b.center.x));
                    sb.Append(",\"y\":").Append(F(b.center.y));
                    sb.Append(",\"w\":").Append(F(b.size.x));
                    sb.Append(",\"h\":").Append(F(b.size.y));
                    sb.Append(",\"vx\":").Append(F(hv.x));
                    sb.Append(",\"vy\":").Append(F(hv.y));
                    sb.Append('}');
                }
            }
            sb.Append("]}");
            return sb.ToString();
        }

        /// <summary>
        /// Returns axis-aligned bounding boxes [xMin, yMin, xMax, yMax] of solid terrain colliders
        /// in the current scene (layer "Terrain" / 8). Intended to be queried once per room.
        /// </summary>
        public static string CaptureGeoJson()
        {
            var gm = GameManager._instance;
            int terrainLayer = LayerMask.NameToLayer("Terrain");
            if (terrainLayer < 0) terrainLayer = 8;

            var sb = new StringBuilder(4096);
            sb.Append("{\"scene\":").Append(JStr(gm?.sceneName ?? "")).Append(",\"solids\":[");
            bool first = true;
            var cols = UnityEngine.Object.FindObjectsByType<Collider2D>(FindObjectsSortMode.None);
            int count = 0;
            foreach (var c in cols)
            {
                if (c == null || !c.enabled || !c.gameObject.activeInHierarchy || c.isTrigger) continue;
                if (c.gameObject.layer != terrainLayer) continue;
                var b = c.bounds;
                if (b.size.x < 0.05f && b.size.y < 0.05f) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append('[')
                  .Append(F(b.min.x)).Append(',')
                  .Append(F(b.min.y)).Append(',')
                  .Append(F(b.max.x)).Append(',')
                  .Append(F(b.max.y)).Append(']');
                if (++count >= 400) break;
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static string GetPrimaryFsmState(GameObject go)
        {
            var fsms = go.GetComponents<PlayMakerFSM>();
            if (fsms == null || fsms.Length == 0) return "";
            // Prefer the main combat/control FSM if present; otherwise concatenate active states.
            foreach (var f in fsms)
            {
                if (f == null || !f.enabled) continue;
                var name = f.FsmName ?? "";
                if (name.IndexOf("Control", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Behaviour", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("Behavior", StringComparison.OrdinalIgnoreCase) >= 0)
                    return f.ActiveStateName ?? "";
            }
            foreach (var f in fsms)
                if (f != null && f.enabled && !string.IsNullOrEmpty(f.ActiveStateName))
                    return f.ActiveStateName;
            return "";
        }

        private static Bounds GetBounds(GameObject go)
        {
            var col = go.GetComponent<Collider2D>();
            if (col != null) return col.bounds;
            return new Bounds(go.transform.position, Vector3.one);
        }

        private static string F(float v) =>
            float.IsNaN(v) || float.IsInfinity(v) ? "0" : Math.Round(v, 3).ToString(CultureInfo.InvariantCulture);

        private static string JStr(string s)
        {
            if (string.IsNullOrEmpty(s)) return "\"\"";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c >= 32) sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }
}
