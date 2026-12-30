using Blasphemous.CheatConsole;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Network;
using Blasphemous.Multiplayer.Client.PvP.Models;
using UnityEngine;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Blasphemous.Multiplayer.Client
{
    public class MultiplayerCommand : ModCommand
    {
        protected override string CommandName => "coop";

        internal IEnumerable<string> CommandPaths() => System.Linq.Enumerable.Select(AddSubCommands().Keys, key => CommandName + " " + key);

        protected override bool AllowUppercase => true;

        protected override Dictionary<string, Action<string[]>> AddSubCommands()
        {
            return new Dictionary<string, Action<string[]>>()
            {
                { "help", ShowHelp },
                { "ver", ShowVersion },
                { "status", Obsolete },
                { "connect", Obsolete },
                { "disconnect", Obsolete },
                { "players", Obsolete },
                { "cherub", CherubPreview },
                { "editor", SetEditor },
                { "f8", SetEditorShortcut },
                { "enemies", SetEnemySync },
                { "invitefriend", SetInviteFriend },
#if COOP_DEBUG_TOOLS
                { "teleport", SetMapTeleport },
                { "hitkill", SetHitKill },
                { "god", SetGodMode },
#endif
#if DEBUG
                { "damage", Damage },
#endif
            };
        }

        private void Obsolete(string[] parameters)
        {
            Write("Use F6 para conexões e coop help para os comandos do editor.");
        }

        private void ShowHelp(string[] parameters)
        {
            Write("coop ver — mostra a versão carregada do mod");
            Write("coop f8 [on|off|status] — controle do atalho F8");
            Write("coop editor [painel|raizes|off] — abre ou fecha o editor");
            Write("coop enemies [on|off] — teste de sincronização de inimigos");
            Write("coop invitefriend [SteamID64|default|off|status] — F9 hospeda e convida. F10 aceita o último convite.");
            Write("F11 desconecta da sessão atual.");
#if COOP_DEBUG_TOOLS
            Write("F12 alterna modo deus, hit kill e teleporte juntos.");
            Write("coop teleport [on|off|status] — selecione a célula no mapa e pressione Espaço");
            Write("coop hitkill [on|off|status] — golpes letais do Penitente");
            Write("coop god [on|off|status] — vida e fervor cheios, sem culpa");
#endif
            Write("coop cherub [allied|familiar|off] — lista e prévias do Querubim");
        }

        private void ShowVersion(string[] parameters)
        {
            if (parameters.Length != 0)
            {
                Write("Uso: coop ver");
                return;
            }

            Write($"Blasphemous Co-op {ModInfo.MOD_VERSION}");
        }

        private void SetInviteFriend(string[] parameters)
        {
            var multiplayer = Main.Multiplayer;
            if (multiplayer?.config == null)
                return;
            string option = parameters.Length == 0 ? "status" :
                parameters.Length == 1 ? parameters[0].ToLowerInvariant() : string.Empty;
            if (option == "status")
            {
                ulong current = multiplayer.SteamSessionManager.GetInviteFriend();
                Write(current == 0 ? "F9 está sem destinatário." : $"Destinatário do F9: {current}.");
                return;
            }
            if (option == "off")
                multiplayer.config.steamInviteFriend = "off";
            else if (option == "default")
                multiplayer.config.steamInviteFriend = string.Empty;
            else if (ulong.TryParse(option, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) &&
                multiplayer.SteamSessionManager.IsSteamFriend(id))
                multiplayer.config.steamInviteFriend = id.ToString(CultureInfo.InvariantCulture);
            else
            {
                Write("Use coop invitefriend <SteamID64 de um amigo Steam>, default, off ou status.");
                return;
            }
            multiplayer.ConfigHandler.Save(multiplayer.config);
            Write(option is "off" or "default" ? "Destinatário do F9 removido." : "Destinatário atualizado. Use F9 em um save aberto para hospedar e convidar.");
        }

#if COOP_DEBUG_TOOLS
        private void SetMapTeleport(string[] parameters)
        {
            if (!TryReadDebugToggle("teleport", parameters, out bool? enabled))
                return;
            if (enabled.HasValue)
                DebugMapTeleport.SetEnabled(enabled.Value);
            Write(DebugMapTeleport.Enabled ? "Teleporte ativado. Destaque uma célula no mapa e pressione Espaço." : "Teleporte desativado.");
        }

        private void SetHitKill(string[] parameters)
        {
            if (!TryReadDebugToggle("hitkill", parameters, out bool? enabled))
                return;
            if (enabled.HasValue)
                DebugPenitentHitKill.Enabled = enabled.Value;
            Write(DebugPenitentHitKill.Enabled ? "Hit kill ativado para o seu Penitente." : "Hit kill desativado.");
        }

        private void SetGodMode(string[] parameters)
        {
            if (!TryReadDebugToggle("god", parameters, out bool? enabled))
                return;
            if (enabled.HasValue)
            {
                DebugPenitentHitKill.GodMode = enabled.Value;
                DebugPenitentHitKill.UpdateGodMode();
            }
            Write(DebugPenitentHitKill.GodMode ? "Modo deus ativado para o seu Penitente." : "Modo deus desativado.");
        }

        private bool TryReadDebugToggle(string command, string[] parameters, out bool? enabled)
        {
            enabled = null;
            string option = parameters.Length == 0 ? "status"
                : parameters.Length == 1 ? parameters[0].ToLowerInvariant()
                : string.Empty;
            switch (option)
            {
                case "on": enabled = true; return true;
                case "off": enabled = false; return true;
                case "status": return true;
                default:
                    Write($"Uso: coop {command} [on|off|status]");
                    return false;
            }
        }
#endif

        private void SetEnemySync(string[] parameters)
        {
            string option = parameters.Length == 1 ? parameters[0].ToLowerInvariant() : string.Empty;
            if (option != "on" && option != "off")
            {
                Write("Uso: coop enemies [on|off]");
                return;
            }
            if (EnemySync.SetEnabled(option == "on"))
                Write("Alteração enviada ao servidor da sessão.");
            else
                Write("Use este comando como anfitrião com a sessão em andamento.");
        }

        private void SetEditorShortcut(string[] parameters)
        {
            string option = parameters.Length == 0 ? "status"
                : parameters.Length == 1 ? parameters[0].ToLowerInvariant()
                : string.Empty;
            if (option != "on" && option != "off" && option != "status")
            {
                Write("Uso: coop f8 [on|off|status]");
                return;
            }

            var panel = Main.Instance != null ? Main.Instance.GetComponent<ConnectionDisplay>() : null;
            if (panel == null)
            {
                Write("O painel co-op ainda não está disponível.");
                return;
            }

            if (option != "status")
                panel.EditorShortcutEnabled = option == "on";
            Write(panel.EditorShortcutEnabled ? "Atalho F8 ativado." : "Atalho F8 desativado.");
        }

        private void SetEditor(string[] parameters)
        {
            string option = parameters.Length == 0 ? "on"
                : parameters.Length == 1 ? parameters[0].ToLowerInvariant()
                : string.Empty;
            bool? selectRoots = null;
            switch (option)
            {
                case "on":
                case "off":
                    break;
                case "painel":
                case "layout":
                    selectRoots = false;
                    break;
                case "raízes":
                case "raizes":
                case "roots":
                    selectRoots = true;
                    break;
                default:
                    Write("Uso: coop editor [painel|raizes|off]");
                    return;
            }

            var panel = Main.Instance != null ? Main.Instance.GetComponent<ConnectionDisplay>() : null;
            if (panel == null)
            {
                Write("O painel co-op ainda não está disponível.");
                return;
            }

            bool enabled = option != "off";
            if (!panel.SetEditor(enabled, selectRoots))
            {
                Write("O editor pode ser aberto quando o Penitente estiver pronto para jogar.");
                return;
            }
            Write(!enabled
                ? "Editor fechado. Os ajustes continuam salvos."
                : "Editor aberto. Feche o console para usar as abas e clique em Sair quando terminar.");
        }

        private void CherubPreview(string[] parameters)
        {
            if (parameters.Length == 1 && string.Equals(parameters[0], "off", StringComparison.OrdinalIgnoreCase))
            {
                MultiplayerMenuArt.PreviewEnabled = false;
                MultiplayerMenuArt.PreviewFamiliar = false;
                Write("Prévia encerrada. O F6 voltou ao modo normal.");
                return;
            }

            if (parameters.Length == 1 &&
                (string.Equals(parameters[0], "allied", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(parameters[0], "familiar", StringComparison.OrdinalIgnoreCase)))
            {
                MultiplayerMenuArt.PreviewEnabled = true;
                MultiplayerMenuArt.PreviewFamiliar = string.Equals(parameters[0], "familiar", StringComparison.OrdinalIgnoreCase);
                string prefix = MultiplayerMenuArt.PreviewFamiliar ? "cherubFamiliar_" : "alliedCherub_";
                int count = 0;
                foreach (var sprite in Resources.FindObjectsOfTypeAll<Sprite>())
                    if (sprite.name.StartsWith(prefix, StringComparison.Ordinal))
                        count++;

                Write(count > 0
                    ? $"Quadros carregados: {count}. Abra o F6 para ver a prévia grande no centro."
                    : "Os sprites desta sequência ainda não estão carregados. Tente depois de ver o efeito em jogo.");
                return;
            }

            if (parameters.Length != 0)
            {
                Write("Uso: coop cherub [allied|familiar|off]");
                return;
            }

            var clips = new SortedDictionary<string, AnimationClip>(StringComparer.OrdinalIgnoreCase);
            foreach (var clip in Resources.FindObjectsOfTypeAll<AnimationClip>())
                if (clip.name.IndexOf("cherub", StringComparison.OrdinalIgnoreCase) >= 0)
                    clips[clip.name] = clip;

            Write("Animações nativas do Querubim carregadas nesta sala:");
            foreach (var entry in clips)
                Write($"{entry.Key} ({entry.Value.length:F2}s)");
            if (clips.Count == 0)
                Write("Nenhuma está carregada. Rode o comando numa sala com Querubim ou logo depois do efeito.");

            Write("Prévia no F6: coop cherub allied ou familiar. Para fechar: coop cherub off.");
        }

        private void Damage(string[] parameters)
        {
            if (!ValidateParameterList(parameters, 2))
                return;

            AttackType type = (AttackType)Enum.Parse(typeof(AttackType), parameters[0]);
            ValidateIntParameter(parameters[1], 0, 255, out int amount);

            ModLog.Warn($"Testing attack {type} with damage {amount}");
            Main.Multiplayer.AttackManager.DamagePlayer_Internal(type, (byte)amount);
        }
    }
}
