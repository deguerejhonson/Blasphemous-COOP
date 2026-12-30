using System;
using System.Collections.Generic;
using System.Globalization;
using Gameplay.GameControllers.Enemies.Projectiles;
using Gameplay.GameControllers.Entities.Weapon;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Blasphemous.Multiplayer.Client;

internal static class ProjectileVisualPrefab
{
    private static readonly Dictionary<string, GameObject> Templates = new();
    private static float _nextLookup;
    private static readonly List<Renderer> Renderers = new();
    private static readonly List<Light> Lights = new();

    internal static Transform Root(Component weapon)
    {
        var projectile = weapon.GetComponentInParent<Projectile>();
        return projectile != null ? projectile.transform : weapon.transform;
    }

    internal static bool HasVisual(Transform root) =>
        root.GetComponentInChildren<Renderer>(true) != null || root.GetComponentInChildren<Light>(true) != null;

    internal static string Key(Component weapon, Transform root)
    {
        string name = root.gameObject.name;
        const string cloneSuffix = "(Clone)";
        if (name.EndsWith(cloneSuffix, StringComparison.Ordinal))
            name = name.Substring(0, name.Length - cloneSuffix.Length).TrimEnd();
        return unchecked((uint)Animator.StringToHash(weapon.GetType().FullName + "|" + name))
            .ToString("x8", CultureInfo.InvariantCulture);
    }

    internal static GameObject Create(string key, Transform parent)
    {
        var prefab = FindTemplate(key);
        if (prefab == null)
            return null;

        var stage = new GameObject("Co-op native projectile visual");
        stage.SetActive(false);
        stage.transform.SetParent(parent, false);
        try
        {
            return PrepareVisual(stage, prefab);
        }
        catch
        {
            Object.Destroy(stage);
            throw;
        }
    }

    private static GameObject PrepareVisual(GameObject stage, GameObject prefab)
    {
        var copy = Object.Instantiate(prefab, stage.transform, false);
        AnchorWorldLines(prefab, copy);
        copy.transform.localPosition = Vector3.zero;
        copy.transform.localRotation = Quaternion.identity;
        copy.transform.localScale = Vector3.one;

        // Remove gameplay before activation. Keep the prefab's own render objects and emitter settings.
        foreach (var script in copy.GetComponentsInChildren<MonoBehaviour>(true))
            if (script != null)
            {
                script.enabled = false;
                Object.DestroyImmediate(script);
            }

        foreach (var collider in copy.GetComponentsInChildren<Collider2D>(true))
            collider.enabled = false;
        foreach (var collider in copy.GetComponentsInChildren<Collider>(true))
            collider.enabled = false;
        foreach (var body in copy.GetComponentsInChildren<Rigidbody2D>(true))
            body.simulated = false;
        foreach (var body in copy.GetComponentsInChildren<Rigidbody>(true))
        {
            body.detectCollisions = false;
            body.isKinematic = true;
        }
        foreach (var component in copy.GetComponentsInChildren<Component>(true))
        {
            if (component == null || component is Transform or Renderer or MeshFilter or ParticleSystem or Animator or Light)
                continue;
            if (component is Behaviour behaviour)
                behaviour.enabled = false;
            Object.DestroyImmediate(component);
        }

        foreach (var system in copy.GetComponentsInChildren<ParticleSystem>(true))
        {
            var collision = system.collision;
            collision.enabled = false;
            var trigger = system.trigger;
            trigger.enabled = false;
        }
        foreach (var animator in copy.GetComponentsInChildren<Animator>(true))
        {
            animator.fireEvents = false;
            if (animator.runtimeAnimatorController != null && animator.GetBehaviours<StateMachineBehaviour>() is { Length: > 0 })
                animator.enabled = false;
        }

        copy.SetActive(true);
        return stage;
    }

    private static void AnchorWorldLines(GameObject prefab, GameObject copy)
    {
        var originals = prefab.GetComponentsInChildren<LineRenderer>(true);
        var replicas = copy.GetComponentsInChildren<LineRenderer>(true);
        for (int i = 0; i < Mathf.Min(originals.Length, replicas.Length); i++)
        {
            var source = originals[i];
            if (!source.useWorldSpace || source.positionCount == 0)
                continue;

            var points = new Vector3[source.positionCount];
            source.GetPositions(points);
            for (int j = 0; j < points.Length; j++)
                points[j] = source.transform.InverseTransformPoint(points[j]);

            var replica = replicas[i];
            replica.useWorldSpace = false;
            replica.SetPositions(points);
        }
    }

    internal static void Show(GameObject visual)
    {
        if (visual == null || visual.activeSelf)
            return;
        visual.SetActive(true);
    }

    internal static GameObject FindTemplate(string key)
    {
        if (Templates.TryGetValue(key, out var cached) && CanUseTemplate(cached))
            return cached;
        if (Time.unscaledTime < _nextLookup)
            return null;
        _nextLookup = Time.unscaledTime + 0.75f;

        foreach (var weapon in Resources.FindObjectsOfTypeAll<Weapon>())
        {
            if (weapon == null)
                continue;
            var root = Root(weapon);
            if (!CanUseTemplate(root.gameObject))
                continue;
            string candidateKey = Key(weapon, root);
            if (!Templates.TryGetValue(candidateKey, out var previous) || !CanUseTemplate(previous) ||
                (previous.scene.IsValid() && !root.gameObject.scene.IsValid()))
                Templates[candidateKey] = root.gameObject;
        }

        return Templates.TryGetValue(key, out var found) && CanUseTemplate(found) ? found : null;
    }

    private static bool CanUseTemplate(GameObject source)
    {
        if (source == null)
            return false;
        if (!source.scene.IsValid())
            return HasVisual(source.transform);

        // A live copy may have its renderers suppressed by UniversalProjectileSync.
        var root = source.transform;
        root.GetComponentsInChildren(true, Renderers);
        bool visible = false;
        foreach (var renderer in Renderers)
            if (renderer != null && renderer.enabled) { visible = true; break; }
        Renderers.Clear();
        if (visible) return true;

        root.GetComponentsInChildren(true, Lights);
        foreach (var light in Lights)
            if (light != null && light.enabled) { visible = true; break; }
        Lights.Clear();
        return visible;
    }

    internal static void Clear()
    {
        Templates.Clear();
        _nextLookup = 0f;
    }
}
