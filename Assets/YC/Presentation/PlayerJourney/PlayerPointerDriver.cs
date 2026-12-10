#if UNITY_EDITOR || DEVELOPMENT_BUILD || YC_EOS_ACCEPTANCE || YC_CROSSPLAY_TABLET || YC_CROSSPLAY_FIXTURE
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace YC.PlayerJourney
{
    public sealed class PlayerPointerDriver
    {
        private static readonly float[] SampleCoords = { 0.5f, 0.15f, 0.85f };
        private static readonly List<RaycastResult> ScratchHits = new List<RaycastResult>(16);
        private static readonly Vector3[] RectCorners = new Vector3[4];
        private static EventSystem cachedEventSystem;
        private static PointerEventData cachedPointer;

        public static Vector2 Position(GameObject target)
        {
            return TryPosition(target, out var position) ? position :
                new Vector2(float.NaN, float.NaN);
        }

        public static bool TryPosition(GameObject target, out Vector2 position)
            => TryPosition(target, out position, out _);

        private static bool TryPosition(GameObject target, out Vector2 position, out bool verifiedHit)
        {
            position = default;
            verifiedHit = false;
            if (target == null || !target.activeInHierarchy) return false;
            var rect = target.transform as RectTransform;
            if (rect != null)
            {
                var canvas = target.GetComponentInParent<Canvas>();
                if (canvas == null || !canvas.isActiveAndEnabled) return false;
                canvas = canvas.rootCanvas;
                var overlay = canvas.renderMode == RenderMode.ScreenSpaceOverlay;
                var camera = overlay ? null : canvas.worldCamera;
                if (!overlay && (camera == null || !camera.isActiveAndEnabled)) return false;
                // 完全在屏幕视口外的 RectTransform 直接跳过 9 次射线采样。
                rect.GetWorldCorners(RectCorners);
                bool anyOnScreen = false;
                float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
                float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
                for (var c = 0; c < 4; c++)
                {
                    var sp = RectTransformUtility.WorldToScreenPoint(camera, RectCorners[c]);
                    if (sp.x < minX) minX = sp.x;
                    if (sp.x > maxX) maxX = sp.x;
                    if (sp.y < minY) minY = sp.y;
                    if (sp.y > maxY) maxY = sp.y;
                }
                anyOnScreen = maxX >= 0f && minX <= Screen.width && maxY >= 0f && minY <= Screen.height;
                if (!anyOnScreen) return false;
                var center = RectTransformUtility.WorldToScreenPoint(camera, rect.TransformPoint(rect.rect.center));
                var ownClickHandler = ExecuteEvents.GetEventHandler<IPointerClickHandler>(target) == target;
                for (var xi = 0; xi < SampleCoords.Length; xi++)
                {
                    var x = SampleCoords[xi];
                    for (var yi = 0; yi < SampleCoords.Length; yi++)
                    {
                        var y = SampleCoords[yi];
                        var pos = RectTransformUtility.WorldToScreenPoint(camera, rect.TransformPoint(new Vector2(
                            Mathf.Lerp(rect.rect.xMin, rect.rect.xMax, x), Mathf.Lerp(rect.rect.yMin, rect.rect.yMax, y))));
                        if (pos.x < 0f || pos.y < 0f || pos.x > Screen.width || pos.y > Screen.height) continue;
                        var hit = Hit(pos);
                        if (BelongsTo(hit, target) && (!ownClickHandler ||
                            ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit) == target))
                        {
                            position = pos;
                            verifiedHit = true;
                            return true;
                        }
                    }
                }
                position = center;
                if (!IsFinite(position) || position.x < 0f || position.y < 0f || position.x > Screen.width || position.y > Screen.height)
                    return false;
                var centerHit = Hit(position);
                if (!BelongsTo(centerHit, target)) return false;
                if (ownClickHandler && ExecuteEvents.GetEventHandler<IPointerClickHandler>(centerHit) != target) return false;
                verifiedHit = true;
                return true;
            }

            // 地图使用 Physics2DRaycaster；按真正参与 EventSystem 命中的相机投影，
            // 不依赖场景是否存在 MainCamera 标签（加载切换期间也可能完全没有相机）。
            var collider2D = target.GetComponentInChildren<Collider2D>();
            var collider3D = target.GetComponentInChildren<Collider>();
            if ((collider2D == null || !collider2D.enabled) &&
                (collider3D == null || !collider3D.enabled)) return false;
            var renderer = target.GetComponentInChildren<Renderer>();
            if (renderer != null && (!renderer.enabled ||
                (renderer is SpriteRenderer sprite && sprite.color.a < .01f))) return false;
            var point = collider2D != null && collider2D.enabled ? collider2D.bounds.center : collider3D.bounds.center;
            foreach (var raycaster in RaycasterManager.GetRaycasters())
            {
                if (!(raycaster is PhysicsRaycaster) || !raycaster.isActiveAndEnabled) continue;
                var camera = raycaster.eventCamera;
                if (camera == null || !camera.isActiveAndEnabled || camera.targetTexture != null) continue;
                var projected = camera.WorldToScreenPoint(point);
                if (projected.z < camera.nearClipPlane || projected.z > camera.farClipPlane ||
                    !camera.pixelRect.Contains(projected)) continue;
                var candidate = new Vector2(projected.x, projected.y);
                if (!BelongsTo(Hit(candidate), target)) continue;
                position = candidate;
                verifiedHit = true;
                return true;
            }
            return false;
        }

        private static bool BelongsTo(GameObject hit, GameObject target) =>
            hit != null && (hit == target || hit.transform.IsChildOf(target.transform));

        private static bool IsFinite(Vector2 position) =>
            !float.IsNaN(position.x) && !float.IsNaN(position.y) &&
            !float.IsInfinity(position.x) && !float.IsInfinity(position.y);

        public static GameObject Hit(Vector2 position)
        {
            var es = EventSystem.current;
            if (!IsFinite(position) || es == null || !es.isActiveAndEnabled) return null;
            if (!ReferenceEquals(cachedEventSystem, es) || cachedPointer == null)
            {
                cachedEventSystem = es;
                cachedPointer = new PointerEventData(es);
            }
            cachedPointer.position = position;
            ScratchHits.Clear();
            es.RaycastAll(cachedPointer, ScratchHits);
            return ScratchHits.Count == 0 ? null : ScratchHits[0].gameObject;
        }

        public static bool Reachable(GameObject target)
        {
            if (target == null || !target.activeInHierarchy) return false;
            var selectable = target.GetComponent<Selectable>();
            if (selectable != null && !selectable.IsInteractable()) return false;
            foreach (var group in target.GetComponentsInParent<CanvasGroup>())
                if (group.alpha < 0.01f || !group.blocksRaycasts) return false;
            if (!TryPosition(target, out var pos, out var verifiedHit)) return false;
            if (pos.x < 0 || pos.y < 0 || pos.x > Screen.width || pos.y > Screen.height) return false;
            return verifiedHit || BelongsTo(Hit(pos), target);
        }

        private static PointerEventData Down(GameObject target)
        {
            if (!Reachable(target)) throw new InvalidOperationException("INPUT_BLOCKED: " + target.name);
            var pos = Position(target);
            var data = new PointerEventData(EventSystem.current)
            {
                pointerId = -1, button = PointerEventData.InputButton.Left, position = pos,
                pressPosition = pos, eligibleForClick = true, clickCount = 1, clickTime = Time.unscaledTime,
                pointerCurrentRaycast = new RaycastResult { gameObject = Hit(pos), screenPosition = pos }
            };
            data.pointerPressRaycast = data.pointerCurrentRaycast;
            var hit = data.pointerCurrentRaycast.gameObject;
            ExecuteEvents.ExecuteHierarchy(hit, data, ExecuteEvents.pointerEnterHandler);
            data.pointerPress = ExecuteEvents.ExecuteHierarchy(hit, data, ExecuteEvents.pointerDownHandler)
                ?? ExecuteEvents.GetEventHandler<IPointerClickHandler>(hit);
            data.rawPointerPress = hit;
            return data;
        }

        public IEnumerator Click(GameObject target)
        {
            var data = Down(target);
            yield return null;
            ExecuteEvents.Execute(data.pointerPress, data, ExecuteEvents.pointerUpHandler);
            var release = ExecuteEvents.GetEventHandler<IPointerClickHandler>(Hit(data.position));
            if (release != data.pointerPress) throw new InvalidOperationException("INPUT_BLOCKED: 抬起时目标已改变");
            ExecuteEvents.Execute(release, data, ExecuteEvents.pointerClickHandler);
        }

        public IEnumerator Drag(GameObject source, GameObject target)
        {
            var end = Position(target);
            var data = Down(source);
            data.pointerDrag = ExecuteEvents.GetEventHandler<IDragHandler>(data.rawPointerPress);
            if (data.pointerDrag == null) throw new InvalidOperationException("INPUT_BLOCKED: 目标不可拖动");
            ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.initializePotentialDrag);
            yield return null;
            data.dragging = true;
            ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.beginDragHandler);
            var start = data.position;
            for (var i = 1; i <= 15; i++)
            {
                var next = Vector2.Lerp(start, end, i / 15f);
                data.delta = next - data.position; data.position = next;
                data.pointerCurrentRaycast = new RaycastResult { gameObject = Hit(next), screenPosition = next };
                ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.dragHandler);
                yield return null;
            }
            if (!Reachable(target)) throw new InvalidOperationException("INPUT_BLOCKED: 放置区不可达");
            ExecuteEvents.ExecuteHierarchy(Hit(end), data, ExecuteEvents.dropHandler);
            ExecuteEvents.Execute(data.pointerDrag, data, ExecuteEvents.endDragHandler);
            ExecuteEvents.Execute(data.pointerPress, data, ExecuteEvents.pointerUpHandler);
            data.dragging = false;
        }
    }
}
#endif
