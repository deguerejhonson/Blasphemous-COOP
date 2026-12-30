using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Audio;
using Blasphemous.Multiplayer.Client.Data;
using Blasphemous.Multiplayer.Client.PvP.Models;
using Framework.Managers;
using Gameplay.GameControllers.Effects.Entity;
using Gameplay.GameControllers.Entities;
using System.Linq;
using Tools.Level.Interactables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    public class OtherPlayerScript : MonoBehaviour, IDamageable
    {
        private PlayerStatus playerStatus;
        private bool playerDead = false;
        private BoxCollider2D bossTargetCollider;
        internal Collider2D ProjectileTargetCollider => bossTargetCollider;
        // The targeting collider is disabled before combat, but its last native shape is valid.
        internal Bounds ArenaBody => new Bounds((Vector2)transform.position + nativeColliderCenter, nativeColliderSize);
        private Vector2 nativeColliderCenter = new(0f, 0.9f);
        private Vector2 nativeColliderSize = new(0.8f, 1.8f);
        private bool nativeColliderEnabled = true;
        private bool nativeColliderReceived;
        private bool bossTargetAllowed;
        private bool taggedForSensors;
        private bool crouchAttackActive;
        private bool resumeCrouchAfterAttack;
        private readonly WorldPlayerName worldName = new();

        internal void UpdateWorldName(Camera camera)
        {
            if (beamTint != null && Time.unscaledTime >= beamTintExpires)
                SetBeamTint(null);
            bool visible = !playerStatus.ExpositoGrabId.HasValue && !PortalHudHidden && !RemotePlayerHud.IsMenuOpen &&
                (HealthPercent.HasValue || Main.Multiplayer.config.displayNametags) &&
                RemotePlayerHud.IsOnScreen(camera.WorldToViewportPoint(VisualRoot.position + Vector3.up));
            worldName.Update(camera, VisualRoot, CharacterRenderer, PlayerName, NameColorIndex, visible);
        }

        private byte deferredCrouchAnimation = byte.MaxValue;

        internal Transform VisualRoot { get; private set; }
        internal SpriteRenderer CharacterRenderer { get; private set; }
        private Animator CharacterAnim { get; set; }
        private Material bodyMaterial;
        private Material beamTint;
        private Material materialBeforeBeam;
        private float beamTintExpires;

        public OtherPlayerAttackScript OtherPlayerAttack { get; private set; }

        public bool IsDead => playerDead || Main.Multiplayer?.WorldResetManager?.IsTeammateDead(PlayerName) == true;
        internal bool ShowsWorldShadow => !IsDead && !PortalHudHidden && CharacterRenderer?.enabled == true;
        internal byte? HealthPercent => playerStatus.HealthPercent;
        internal bool PortalHudHidden { get; set; }
        internal ushort Ping => playerStatus.Ping;
        internal byte NameColorIndex => playerStatus.NameColor;
        internal Texture2D SkinTexture => playerStatus.SkinTexture;
        internal Color NameColor => PlayerNameColors.Get(NameColorIndex);
        public string PlayerName => playerStatus != null ? playerStatus.Name : name;
        public byte Team => playerStatus != null ? playerStatus.Team : byte.MaxValue;

        public bool IsFacingRight => !CharacterRenderer.flipX;

        // Adds necessary components & initializes them
        public void SetupPlayer(PlayerStatus status)
        {
            playerStatus = status;
            playerStatus.SkinUpdateStatus = PlayerStatus.SkinStatus.NoUpdate;

            // The presentation follows independently of the combat colliders.
            VisualRoot = new GameObject("Presentation").transform;
            VisualRoot.SetParent(transform, false);
            var body = new GameObject("Penitent body");
            body.transform.SetParent(VisualRoot, false);

            var local = Core.Logic?.Penitent;
            var nativeRenderer = local != null ? local.SpriteRenderer : null;
            CharacterRenderer = body.AddComponent<SpriteRenderer>();
            var material = UnityReferences.PlayerMaterial;
            if (material != null)
            {
                bodyMaterial = new Material(material);
                CharacterRenderer.material = bodyMaterial;
            }
            if (nativeRenderer != null)
            {
                body.layer = nativeRenderer.gameObject.layer;
                CharacterRenderer.sortingLayerID = nativeRenderer.sortingLayerID;
                CharacterRenderer.sortingOrder = nativeRenderer.sortingOrder;
                if (material != null && material.HasProperty("_ColorizeStrength") &&
                    nativeRenderer.GetComponent<MasterShaderEffects>()?.applyLevelEffects == true)
                {
                    var shader = body.AddComponent<MasterShaderEffects>();
                    shader.applyLevelEffects = false;
                    Core.Logic.CurrentLevelConfig?.ApplyLevelColorEffects(shader);
                }
            }
            else
                CharacterRenderer.sortingLayerName = "Player";
            CharacterRenderer.enabled = false;

            // Animation
            CharacterAnim = body.AddComponent<Animator>();
            CharacterAnim.runtimeAnimatorController = UnityReferences.PlayerAnimator;
            body.AddComponent<RemotePenitentAnimationEvents>().Player = this;

            // Native proximity sensors read the tag on the collider's own object.
            // The separate presentation and sword must never impersonate a player.
            bossTargetCollider = gameObject.AddComponent<BoxCollider2D>();
            bossTargetCollider.isTrigger = true;
            bossTargetCollider.size = nativeColliderSize;
            if (local != null)
                gameObject.layer = local.gameObject.layer;
            bossTargetCollider.enabled = false;
            RefreshTargetCollider();

            // Sword handler
            GameObject sword = new GameObject("Sword");
            sword.transform.SetParent(transform);
            OtherPlayerAttack = sword.AddComponent<OtherPlayerAttackScript>();
            OtherPlayerAttack.SetupAttack(VisualRoot);
        }

        private const float PositionBlendDuration = 0.06f;
        private const float LadderTopBlendDuration = 0.09f;
        private const float MaxVisualOffset = 0.9f;
        private const float SnapDistanceSquared = 9f;

        private bool _receivedPosition;
        private Vector2 _visualPositionFrom;
        private float _visualPositionStart;
        private float _visualPositionDuration;
        private float _ladderPositionUntil;
        private Transform _ridingCabin;
        private Vector2 _ridingOffset;
        private float _ridingUntil;

        internal int TrailPositionEpoch { get; private set; }

        internal float VisualPositionBlendDuration(float now) =>
            now < _ladderPositionUntil ? LadderTopBlendDuration : PositionBlendDuration;

        internal Vector2 ReadTrailDisplayPosition(float now)
        {
            UpdateVisualPosition(now);
            return VisualRoot.position;
        }

        internal void SetElevatorRider(Transform cabin, Vector2 offset)
        {
            _ridingCabin = cabin;
            _ridingOffset = offset;
            float now = Time.unscaledTime;
            _ridingUntil = now + 0.8f;
            if (cabin != null)
                UpdateVisualPosition(now);
            RefreshTargetCollider();
        }

        internal void SmoothLadderTop() => _ladderPositionUntil = Time.unscaledTime + 0.18f;

        public Vector2 CurrentPosition
        {
            set
            {
                float now = Time.unscaledTime;
                if (IsRidingCabin(now))
                    return;

                float distanceSquared = (value - (Vector2)transform.position).sqrMagnitude;
                if (_receivedPosition && distanceSquared == 0f)
                    return;

                bool ladderTop = now < _ladderPositionUntil;
                UpdateVisualPosition(now);
                Vector2 displayed = VisualRoot.position;
                transform.position = value;
                if (!_receivedPosition || distanceSquared >= (ladderTop ? 4f : SnapDistanceSquared))
                {
                    TrailPositionEpoch++;
                    SnapVisualPosition();
                }
                else
                {
                    // Restart from what was displayed, including when several packets arrive in one frame.
                    _visualPositionFrom = value + Vector2.ClampMagnitude(displayed - value, MaxVisualOffset);
                    _visualPositionStart = now;
                    _visualPositionDuration = VisualPositionBlendDuration(now);
                    VisualRoot.position = _visualPositionFrom;
                }
                _receivedPosition = true;
                RefreshTargetCollider();
            }
        }

        internal void ApplyTransitionPosition(Vector2 position, byte animation)
        {
            if (animation < AnimationStates.animations.Length)
            {
                string state = AnimationStates.animations[animation].name;
                if (state == MainPlayerManager.ClimbLedge)
                {
                    CurrentAnimation = animation;
                    CharacterAnim.Update(0f);
                }
                else if (MainPlayerManager.IsLadderTopTransition(state))
                {
                    CurrentAnimation = animation;
                    SmoothLadderTop();
                }
            }
            CurrentPosition = position;
        }

        private bool ladderClimbing;
        private bool ladderPaused;

        internal void SetLadderPaused(bool paused)
        {
            ladderPaused = paused;
            if (ladderClimbing)
                CharacterAnim.speed = paused ? 0f : 1f;
        }

        public void SetCrouchAttackSpeed(float speed)
        {
            CharacterAnim.speed = Mathf.Clamp(speed, 0.1f, 3f);
        }

        public void SetCrouchAttackActive(bool active)
        {
            if (active)
            {
                crouchAttackActive = true;
                resumeCrouchAfterAttack = false;
                deferredCrouchAnimation = byte.MaxValue;
                CharacterAnim.SetBool("IS_CROUCH", true);
                CharacterAnim.SetBool("CROUCH_ATTACKING", true);
                ModLog.Info($"[CoopDiag][Crouch active apply] player={PlayerName} active=True crouch={CharacterAnim.GetBool("IS_CROUCH")} attacking={CharacterAnim.GetBool("CROUCH_ATTACKING")}");
                return;
            }

            resumeCrouchAfterAttack |= crouchAttackActive;
            crouchAttackActive = false;
            CharacterAnim.SetBool("CROUCH_ATTACKING", false);
            CharacterAnim.speed = 1f;
            byte deferredAnimation = deferredCrouchAnimation;
            deferredCrouchAnimation = byte.MaxValue;
            ModLog.Info($"[CoopDiag][Crouch active apply] player={PlayerName} active=False deferred={deferredAnimation}");
            if (deferredAnimation != byte.MaxValue)
                CurrentAnimation = deferredAnimation;
        }

        internal int CurrentAnimationHash => CharacterAnim.GetCurrentAnimatorStateInfo(0).fullPathHash;

        public byte CurrentAnimation
        {
            set
            {
                // If this player was previously assumed dead but now they are receiving another anim, turn them alive again
                if (playerDead && Main.Multiplayer.WorldResetManager.IsTeammateDead(PlayerName))
                    return;
                if (playerDead)
                    SetDeathStatus(false);

                if (value < 240)
                {
                    // Regular animation
                    if (playerStatus.SpecialAnimation > 0)
                    {
                        // Change back to regular animations
                        CharacterAnim.runtimeAnimatorController = UnityReferences.PlayerAnimator;
                        playerStatus.SpecialAnimation = 0;
                    }
                    PlayerAnimState animState = AnimationStates.animations[value];
                    bool isCrouchAttack = animState.name == "Crouch Attack";
                    bool isCrouchTransition = animState.name == "Crouch Down" || animState.name == "Crouch Up";
                    if (crouchAttackActive && isCrouchTransition)
                    {
                        deferredCrouchAnimation = value;
                        ModLog.Info($"[CoopDiag][Crouch animation deferred] player={PlayerName} animation={animState.name}");
                        return;
                    }
                    // Returning to a held crouch should start at the settled pose.
                    float startTime = resumeCrouchAfterAttack && animState.name == "Crouch Down" ? 0.999f : 0f;
                    resumeCrouchAfterAttack = false;
                    if (!isCrouchAttack)
                    {
                        crouchAttackActive = false;
                        deferredCrouchAnimation = byte.MaxValue;
                    }

                    hitPauseUntil = 0f;
                    ladderClimbing = MainPlayerManager.IsLadderClimb(animState.name);
                    if (!ladderClimbing)
                        ladderPaused = false;
                    CharacterAnim.speed = ladderClimbing && ladderPaused ? 0f : 1f;
                    CharacterAnim.SetBool("IS_CROUCH", false);
                    CharacterAnim.SetBool("CROUCH_ATTACKING", false);

                    // Movement on the ladder changes speed independently of the animation state.

                    // Set required parameters to keep player object in this animation
                    for (int i = 0; i < animState.parameterNames.Length; i++)
                        CharacterAnim.SetBool(animState.parameterNames[i], animState.parameterValues[i]);
                    if (isCrouchAttack)
                        CharacterAnim.SetBool("CROUCH_ATTACKING", true);
                    CharacterAnim.Play(animState.name, 0, startTime);
                    if (animState.name == "Crouch Attack")
                    {
                        AnimatorStateInfo receivedState = CharacterAnim.GetCurrentAnimatorStateInfo(0);
                        ModLog.Info($"[CoopDiag][Crouch RX] player={PlayerName} animation={animState.name} requestedCrouch={CharacterAnim.GetBool("IS_CROUCH")} actualHash={receivedState.fullPathHash} normalized={receivedState.normalizedTime:F3} speed={CharacterAnim.speed:F2} flipX={CharacterRenderer.flipX}");
                    }
                }
                else
                {
                    resumeCrouchAfterAttack = false;
                    if (ladderClimbing)
                    {
                        ladderClimbing = false;
                        ladderPaused = false;
                        CharacterAnim.speed = 1f;
                    }
                    // Special animation
                    if (PlaySpecialAnimation(value))
                    {
                        playerStatus.SpecialAnimation = value;
                        ModLog.Info("Playing special animation for " + name);
                    }
                    else
                        ModLog.Warn("Failed to play special animation for " + name);
                }
            }
        }

        public bool CurrentDirection
        {
            set
            {
                CharacterRenderer.flipX = value;
            }
        }

        private int interactionVisualCount;
        private bool bodyVisible;

        internal void RefreshBodyVisibility() =>
            CharacterRenderer.enabled = bodyVisible && interactionVisualCount == 0 && !playerStatus.ExpositoGrabId.HasValue;

        internal void SuppressBodyForInteractionVisual()
        {
            interactionVisualCount++;
            RefreshBodyVisibility();
        }

        internal void ReleaseBodyFromInteractionVisual()
        {
            if (interactionVisualCount > 0 && --interactionVisualCount == 0)
            {
                SnapVisualPosition();
                RefreshBodyVisibility();
            }
        }

        public void ApplySkinTexture()
        {
            bodyVisible = true;
            RefreshBodyVisibility();
            var material = beamTint != null ? beamTint : CharacterRenderer.material;
            if (material.HasProperty("_PaletteTex"))
                material.SetTexture("_PaletteTex", playerStatus.SkinTexture);
            if (materialBeforeBeam != null && materialBeforeBeam.HasProperty("_PaletteTex"))
                materialBeforeBeam.SetTexture("_PaletteTex", playerStatus.SkinTexture);
        }

        internal void SetBeamTint(Material template)
        {
            if (template == null)
            {
                if (beamTint != null)
                {
                    CharacterRenderer.sharedMaterial = materialBeforeBeam;
                    Destroy(beamTint);
                    beamTint = null;
                    materialBeforeBeam = null;
                }
                return;
            }

            beamTintExpires = Time.unscaledTime + 0.8f;
            if (beamTint != null)
                return;
            materialBeforeBeam = CharacterRenderer.material;
            beamTint = new Material(template);
            if (beamTint.HasProperty("_PaletteTex"))
                beamTint.SetTexture("_PaletteTex", playerStatus.SkinTexture);
            CharacterRenderer.sharedMaterial = beamTint;
        }

        private void OnDestroy()
        {
            if (beamTint != null)
                Destroy(beamTint);
            if (bodyMaterial != null)
                Destroy(bodyMaterial);
        }

        // Gets the animator controller of an interactable object in the scene & plays special animation
        private bool PlaySpecialAnimation(byte type)
        {
            if (type == 240 || type == 241 || type == 242)
            {
                // Prie Dieu
                PrieDieu priedieu = FindObjectOfType<PrieDieu>();
                if (priedieu == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = priedieu.transform.GetChild(4).GetComponent<Animator>().runtimeAnimatorController;
                if (type == 240)
                {
                    CharacterAnim.SetTrigger("ACTIVATION");
                }
                else if (type == 241)
                {
                    CharacterAnim.SetTrigger("KNEE_START");
                }
                else
                {
                    CharacterAnim.Play("Stand Up");
                }
            }
            else if (type == 243 || type == 244)
            {
                // Collectible item
                CollectibleItem item = FindObjectOfType<CollectibleItem>();
                if (item == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = item.transform.GetChild(1).GetComponent<Animator>().runtimeAnimatorController;
                CharacterAnim.Play(type == 244 ? "Floor Collection" : "Halfheight Collection");
            }
            else if (type == 245)
            {
                // Chest
                Chest chest = FindObjectOfType<Chest>();
                if (chest == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = chest.transform.GetChild(2).GetComponent<Animator>().runtimeAnimatorController;
                CharacterAnim.SetTrigger("USED");
            }
            else if (type == 246)
            {
                // Lever
                Lever lever = FindObjectOfType<Lever>();
                if (lever == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = lever.transform.GetChild(2).GetComponent<Animator>().runtimeAnimatorController;
                CharacterAnim.SetTrigger("DOWN");
            }
            else if (type == 247 || type == 248 || type == 249)
            {
                // Door
                Door door = FindObjectOfType<Door>();
                if (door == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = door.transform.GetChild(3).GetComponent<Animator>().runtimeAnimatorController;
                if (type == 247)
                {
                    CharacterAnim.SetTrigger("OPEN_ENTER");
                }
                else if (type == 248)
                {
                    CharacterAnim.SetTrigger("CLOSED_ENTER");
                }
                else
                {
                    CharacterAnim.SetTrigger("KEY_ENTER");
                }
            }
            else if (type == 250 || type == 251)
            {
                // Fake penitent
                GameObject logic = GameObject.Find("LOGIC");
                if (logic == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = logic.transform.GetChild(3).GetComponent<Animator>().runtimeAnimatorController;
                CharacterAnim.Play(type == 250 ? "FakePenitent laydown" : "FakePenitent gettingUp");
            }
            else
            {
                return false;
            }

            return true;
        }

        // Finishes playing a special animation and returns to idle
        public void FinishSpecialAnimation()
        {
            if (playerStatus.SpecialAnimation >= 247 && playerStatus.SpecialAnimation <= 249)
            {
                // If finished entering door, disable renderer
                bodyVisible = false;
                RefreshBodyVisibility();
            }

            CurrentAnimation = 0;
        }

        // Check if death animation is playing
        private float hitPauseUntil;
        private float speedBeforeHitPause;

        internal void PauseSwordImpact(float duration)
        {
            if (!(duration > 0f && duration <= 1f) || CharacterAnim == null ||
                !CharacterAnim.enabled || ladderClimbing)
                return;

            if (CharacterAnim.speed != 0f || hitPauseUntil == 0f)
                speedBeforeHitPause = CharacterAnim.speed;
            hitPauseUntil = Mathf.Max(hitPauseUntil, Time.time + duration);
            CharacterAnim.speed = 0f;
        }

        private FMOD.Studio.EventInstance ladderSlideSound;

        internal void SetLadderSlideSound(bool sliding)
        {
            if (ladderSlideSound.isValid())
            {
                if (sliding)
                    return;
                ladderSlideSound.stop(FMOD.Studio.STOP_MODE.ALLOWFADEOUT);
                ladderSlideSound.release();
                ladderSlideSound = default;
            }
            if (!sliding || Core.Audio == null)
                return;
            ladderSlideSound = Core.Audio.CreateCatalogEvent("PenitentSlidingLadder", transform.position);
            if (!ladderSlideSound.isValid())
                return;
            PlayerAudioSyncManager.ApplySpatialAudio(ladderSlideSound, transform.position);
            ladderSlideSound.start();
        }

        private void OnDisable() => SetLadderSlideSound(false);

        private void Update()
        {
            if (ladderSlideSound.isValid())
                PlayerAudioSyncManager.ApplySpatialAudio(ladderSlideSound, transform.position);
            UpdatePlayer();
        }

        private void UpdatePlayer()
        {
            if (hitPauseUntil != 0f && Time.time >= hitPauseUntil)
            {
                hitPauseUntil = 0f;
                if (CharacterAnim != null && CharacterAnim.speed == 0f && !(ladderClimbing && ladderPaused))
                    CharacterAnim.speed = speedBeforeHitPause;
            }
            AnimatorStateInfo state = CharacterAnim.GetCurrentAnimatorStateInfo(0);
            if (!playerDead && state.normalizedTime >= 0.95f && (state.IsName("Death") || state.IsName("Death Spike") || state.IsName("Death Fall") || state.IsName("Grounding Over")))
                SetDeathStatus(true);
        }

        private bool IsRidingCabin(float now) => _ridingCabin != null && now < _ridingUntil;

        private void LateUpdate()
        {
            float now = Time.unscaledTime;
            UpdateVisualPosition(now);
            RefreshTargetCollider();
        }

        internal void ApplyNativeCollider(Vector2 center, Vector2 size, bool active)
        {
            bool changed = !nativeColliderReceived || nativeColliderCenter != center ||
                nativeColliderSize != size || nativeColliderEnabled != active;
            nativeColliderCenter = center;
            nativeColliderSize = size;
            nativeColliderEnabled = active;
            nativeColliderReceived = true;
            RefreshTargetCollider();
#if COOP_DEBUG_TOOLS
            if (changed)
            {
                Bounds bounds = bossTargetCollider != null ? bossTargetCollider.bounds : default;
                Vector2 displayed = VisualRoot != null ? (Vector2)VisualRoot.position : (Vector2)transform.position;
                ModLog.Info($"[CoopDiag][Remote hitbox] player={PlayerName} update=native nativeEnabled={active} targetEnabled={bossTargetCollider != null && bossTargetCollider.enabled} center={center} size={size} authorityRoot={(Vector2)transform.position} targetBounds={bounds.center}/{bounds.size} displayed={displayed} presentationOffset={(Vector2)(displayed - (Vector2)transform.position)}");
            }
#endif
        }

        private void RefreshTargetCollider()
        {
            if (bossTargetCollider == null)
                return;

            // Keep combat on the latest network position and native collider state. VisualRoot
            // intentionally blends received positions for presentation, so including its offset
            // would make authoritative hits lag behind the remote Penitent's latest state.
            Vector2 offset = nativeColliderCenter;
            if (bossTargetCollider.size != nativeColliderSize)
                bossTargetCollider.size = nativeColliderSize;
            bool offsetChanged = bossTargetCollider.offset != offset;
            if (offsetChanged)
                bossTargetCollider.offset = offset;
            // CheckTrigger2D tests the tag on exit too. Keep it stable when death,
            // invulnerability or an authority change disables the collider.
            bool participates = Team == Main.Multiplayer.PlayerTeam;
            if (participates != taggedForSensors)
            {
                gameObject.tag = participates ? RemotePenitentTag.Player : RemotePenitentTag.Inactive;
                taggedForSensors = participates;
            }
            bool enabled = bossTargetAllowed && _receivedPosition && nativeColliderReceived && nativeColliderEnabled && !IsDead;
            if (bossTargetCollider.enabled != enabled)
                bossTargetCollider.enabled = enabled;
        }

        private void UpdateVisualPosition(float now)
        {
            if (IsRidingCabin(now))
            {
                transform.position = (Vector2)_ridingCabin.position + _ridingOffset;
                _receivedPosition = true;
                SnapVisualPosition();
            }
            else if (_visualPositionDuration > 0f)
            {
                float progress = (now - _visualPositionStart) / _visualPositionDuration;
                if (progress >= 1f)
                    SnapVisualPosition();
                else
                    VisualRoot.position = Vector2.Lerp(_visualPositionFrom, transform.position, progress);
            }
        }

        private void SnapVisualPosition()
        {
            _visualPositionDuration = 0f;
            VisualRoot.localPosition = Vector3.zero;
            RefreshTargetCollider();
        }

        private void SetDeathStatus(bool dead)
        {
            playerDead = dead;
            CharacterAnim.enabled = !dead;
            OtherPlayerAttack.SetHitboxStatus(!dead);
            bossTargetAllowed = !dead &&
                (Main.Multiplayer.BossSyncManager.HasActiveHostBossFight || EnemySync.HasAuthoritativeTargets);
            RefreshTargetCollider();
        }

        internal void HandleRespawn()
        {
            bool wasGrabbedByExposito = playerStatus.ExpositoGrabId.HasValue;
            playerStatus.ExpositoGrabId = null;
            if (playerDead || wasGrabbedByExposito)
            {
                SetDeathStatus(false);
                CurrentAnimation = 0;
            }
            RefreshBodyVisibility();
        }

        public void SetBossTargetEnabled(bool enabled)
        {
            bossTargetAllowed = enabled;
            RefreshTargetCollider();
        }

        // Finish a special animation when the event is received
        public void LaunchEvent(string eventName)
        {
            if (eventName == "INTERACTION_END")
                FinishSpecialAnimation();
        }

        public bool BleedOnImpact() => false;
        public bool SparkOnImpact() => false;
        public Vector3 GetPosition() => VisualRoot != null ? VisualRoot.position : transform.position;

        public void Damage(Hit hit)
        {
            if (UniversalProjectileSync.TryRelayValidatedHit(this, hit))
                return;

            Entity attackerEntity = hit.AttackingEntity != null
                ? hit.AttackingEntity.GetComponentInParent<Entity>()
                : null;
            attackerEntity = (Entity)BossSync.ExpositoWurmSync.DamageOwner(attackerEntity, hit.AttackingEntity) ?? attackerEntity;
            attackerEntity = (Entity)BossSync.BurntFaceSync.DamageOwner(attackerEntity, hit.AttackingEntity) ?? attackerEntity;
            attackerEntity = (Entity)BossSync.ThreeAnguishesSync.DamageOwner(attackerEntity, hit.AttackingEntity) ?? attackerEntity;
            attackerEntity = (Entity)BossSync.TenPiedadSync.DamageOwner(attackerEntity, hit.AttackingEntity) ?? attackerEntity;
            attackerEntity = BossSync.BossChoreographySync.DamageOwner(attackerEntity, hit.AttackingEntity);
            if (Main.Multiplayer.SteamSessionManager.IsHost &&
                Main.Multiplayer.BossSyncManager.HasActiveHostBossFight && attackerEntity != null &&
                !Main.Multiplayer.BossSyncManager.IsCurrentBoss(attackerEntity))
            {
                ModLog.Warn($"Remote hit callback during boss fight was not recognized as the active boss: " +
                    $"source {hit.AttackingEntity.name}, entity {attackerEntity.name}, {hit.DamageType}/{hit.DamageElement}, {hit.DamageAmount} damage");
            }
            if (Main.Multiplayer.SteamSessionManager.IsHost &&
                Main.Multiplayer.BossSyncManager.IsCurrentBoss(attackerEntity))
            {
                Main.Multiplayer.BossSyncManager.SendBossPlayerDamage(playerStatus.Name, attackerEntity, hit);
                return;
            }

            var projectileOwner = UniversalProjectileSync.CurrentOwner ?? UniversalProjectileSync.GetHitOwner(hit.AttackingEntity);
            if (EnemySync.IsAuthoritativeEnemy(projectileOwner))
            {
                EnemySync.RelayPlayerHit(playerStatus.Name, projectileOwner, hit);
                return;
            }

            if (EnemySync.IsAuthoritativeEnemy(attackerEntity))
            {
                EnemySync.RelayPlayerHit(playerStatus.Name, attackerEntity, hit);
                return;
            }

            Config config = Main.Multiplayer.config;
            if (!config.enablePvP || (!config.enableFriendlyFire && Main.Multiplayer.PlayerTeam == playerStatus.Team))
                return;

            AttackType attack = CalculateAttack(hit);
            if (attack == AttackType.NoDamage || _blockedAttacks.Contains(attack))
                return;

            // Calculate damage amount based on attack type, sword level, and equipment
            float damageAmount = Main.Multiplayer.DamageCalculator.CalculateOffense(attack);

            ModLog.Warn($"Sending hit {attack} to {playerStatus.Name} ({damageAmount} damage)");
            Core.Logic.Penitent.Audio.PlaySimpleHitToEnemy();
            Main.Multiplayer.AttackManager.ShowDamageEffects(playerStatus.Name);
            Main.Multiplayer.NetworkManager.SendAttack(playerStatus.Name, attack, (byte)damageAmount);
        }

        private AttackType CalculateAttack(Hit hit)
        {
            string attacker = hit.AttackingEntity.name;
            string animation = AnimationStates.animations
                .Select(x => x.name)
                .FirstOrDefault(x => Core.Logic.Penitent.Animator.GetCurrentAnimatorStateInfo(0).IsName(x)) ?? "Unknown";
            DamageArea.DamageType type = hit.DamageType;
            DamageArea.DamageElement element = hit.DamageElement;
            float force = hit.Force;

            ModLog.Info($"{playerStatus.Name} received damage [{attacker},{animation},{type},{element},{force}]");
            //Main.Multiplayer.LogError("Hit sound id: " + hit.HitSoundId);

            if (attacker == "Penitent(Clone)")
            {
                if (animation == "Combo_4")
                {
                    return AttackType.ComboNormal;
                }
                if (animation == "ComboFinisherUp")
                {
                    return AttackType.ComboUp;
                }
                if (animation == "ComboFinisherDown")
                {
                    return AttackType.ComboDown;
                }
                if (animation == "Charged Attack")
                {
                    return hit.Force == 0 ? AttackType.ChargedProjectile : AttackType.Charged;
                }
                if (animation == "AuraTransform")
                {
                    return force == 0 ? AttackType.PrayerHit : AttackType.Lorquiana;
                }
                if (Core.Logic.Penitent.LungeAttack.IsUsingAbility)
                {
                    return AttackType.Lunge;
                }
                if (Core.Logic.Penitent.VerticalAttack.IsUsingAbility)
                {
                    return AttackType.Vertical;
                }

                return force == 0 ? AttackType.RangedExplosion : AttackType.Slash;
            }
            
            if (attacker == "RangeAttackProjectile(Clone)")
            {
                return AttackType.Ranged;
            }
            if (attacker == "PenitentCloisteredGemBullet(Clone)")
            {
                return AttackType.Gem;
            }
            if (attacker == "PR203ElmFireTrapLightning(Clone)" || attacker.StartsWith("ElmFireTrap")) // This might be triggered by real traps in MaH
            {
                return AttackType.Tirana;
            }
            if (attacker == "PenitentVerticalBeam(Clone)")
            {
                return AttackType.Debla;
            }
            if (attacker == "PenitentTarantoDivineLight(Clone)")
            {
                return AttackType.Taranto;
            }
            if (attacker == "CrawlerBullet_Base(Clone)")
            {
                return AttackType.Verdiales;
            }
            if (attacker == "PrayerPoisonAreaEffect(Clone)")
            {
                return AttackType.PoisonMist;
            }
            if (attacker.StartsWith("PenitentShield"))
            {
                return AttackType.Shield;
            }
            if (attacker == "MiriamPortalPrayer(Clone)")
            {
                return AttackType.Miriam;
            }
            if (attacker.StartsWith("MiriamSpike"))
            {
                return AttackType.MiriamSpike;
            }
            if (attacker == "GuardianPrayer(Clone)")
            {
                return AttackType.Aubade;
            }

            // Cherubs
            // Cante Jondo

            return AttackType.NoDamage;
        }

        private readonly AttackType[] _blockedAttacks =
        {
            AttackType.Ranged,
            AttackType.ChargedProjectile,
            AttackType.RangedExplosion,
            AttackType.Gem,
            AttackType.PrayerHit,
            AttackType.Taranto,
            AttackType.Verdiales,
            AttackType.Lorquiana,
            AttackType.Tirana,
            AttackType.PoisonMist,
            AttackType.Shield,
            AttackType.Miriam,
            AttackType.Aubade,
            AttackType.Cherubs,
            AttackType.CanteJondo,
        };
    }

    internal sealed class RemotePenitentAnimationEvents : MonoBehaviour
    {
        internal OtherPlayerScript Player { get; set; }

        public void LaunchEvent(string eventName) => Player?.LaunchEvent(eventName);
    }
}
