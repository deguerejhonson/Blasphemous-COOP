using System.Reflection;
using Framework.Managers;
using Gameplay.GameControllers.Effects.Entity.BlobShadow;
using Gameplay.GameControllers.Entities;
using HarmonyLib;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client;

internal sealed class EnemyShadowVisibility : MonoBehaviour
{
    private static readonly AccessTools.FieldRef<BlobShadow, SpriteRenderer> ShadowRenderer =
        AccessTools.FieldRefAccess<BlobShadow, SpriteRenderer>("blobSpriteRenderer");
    private static readonly MethodInfo ReturnToPool = AccessTools.DeclaredMethod(typeof(BlobShadow), "EntityOnEntityDie");

    private BlobShadow _shadow;
    private Enemy _enemy;
    private SpriteRenderer _renderer;

    internal static void Hide(Enemy enemy)
    {
        var shadow = enemy.Shadow;
        if (shadow == null || shadow.Owner != enemy)
            return;

        var renderer = ShadowRenderer(shadow);
        var state = shadow.GetComponent<EnemyShadowVisibility>();
        if (renderer == null || (!renderer.enabled && (state == null || !state.enabled)))
            return;

        if (state == null)
            state = shadow.gameObject.AddComponent<EnemyShadowVisibility>();
        state._shadow = shadow;
        state._enemy = enemy;
        state._renderer = renderer;
        state.enabled = true;
        renderer.enabled = false;
    }

    private void LateUpdate()
    {
        if (_shadow == null || _renderer == null)
        {
            enabled = false;
            return;
        }

        // A pooled BlobShadow can retain the same GameObject while it changes owners.
        if (ReferenceEquals(_shadow.Owner, _enemy))
        {
            if (_enemy != null)
            {
                if (EnemySync.ShouldHideEnemyShadow(_enemy))
                {
                    _renderer.enabled = false;
                    return;
                }
            }
            else
            {
                var pool = Core.Logic?.CurrentLevelConfig?.BlobShadowManager;
                if (pool != null && _shadow.transform.parent == pool.transform && ReturnToPool != null)
                {
                    ReturnToPool.Invoke(_shadow, null);
                    _renderer.enabled = true;
                }
                enabled = false;
                return;
            }
        }

        _renderer.enabled = true;
        enabled = false;
    }

    [HarmonyPatch]
    private static class GuardNativeShadow
    {
        private static System.Collections.Generic.IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(BlobShadow), nameof(BlobShadow.SetEntity));
            yield return AccessTools.DeclaredMethod(typeof(BlobShadow), "LateUpdate");
        }

        private static void Postfix(BlobShadow __instance)
        {
            if (Main.Multiplayer?.NetworkManager?.IsConnected == true &&
                __instance.Owner is Enemy enemy && enemy != null && EnemySync.ShouldHideEnemyShadow(enemy))
                Hide(enemy);
        }
    }
}
