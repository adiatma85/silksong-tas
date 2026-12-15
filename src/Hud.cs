using UnityEngine;

namespace SilksongTAS
{
    internal static class Hud
    {
        private static GUIStyle _style;

        public static void Draw()
        {
            if (TasRunner.State == TasState.Idle && TasRunner.LastError == null) return;
            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.label) { fontSize = 18, richText = true };
                _style.normal.textColor = Color.white;
            }

            var hero = HeroController.instance;
            string pos = "";
            if (hero != null)
            {
                var p = hero.transform.position;
                var v = hero.Body != null ? hero.Body.linearVelocity : Vector2.zero;
                pos = $"\npos ({p.x:F3}, {p.y:F3})  vel ({v.x:F3}, {v.y:F3})";
            }

            var text =
                $"<b>TAS {TasRunner.State}</b>{(TasRunner.FastForwarding ? " [FF]" : "")}{(TasRunner.Waiting ? " [wait-playing]" : "")}\n" +
                $"frame {TasRunner.Frame}  line {TasRunner.CurrentSourceLine}  keys {TasScript.FormatKeys(TasRunner.CurrentKeys)}" +
                pos +
                (TasRunner.LastError != null ? $"\n<color=#ff6060>{TasRunner.LastError}</color>" : "");

            GUI.Box(new Rect(8, 8, 560, hero != null ? 84 : 60), GUIContent.none);
            GUI.Label(new Rect(16, 12, 548, 80), text, _style);
        }
    }
}
