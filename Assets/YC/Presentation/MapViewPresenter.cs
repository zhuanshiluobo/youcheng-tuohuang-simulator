using System.Collections.Generic;
using YC.Domain.Influence;
using YC.Domain.Maps;
using YC.Domain.Scoring;
using YC.Domain.State;
using YC.Domain.Items;
using YC.Presentation.Maps;
using YC.Presentation.Workflows;
using UnityEngine;

namespace YC.Presentation
{
    public sealed class MapViewPresenter
    {
        private static readonly Unity.Profiling.ProfilerMarker InfluenceRefreshMarker = new Unity.Profiling.ProfilerMarker("YC.MapInfluenceRefresh");
        private static readonly Unity.Profiling.ProfilerMarker InfluenceSnapshotMarker = new Unity.Profiling.ProfilerMarker("YC.MapInfluenceSnapshot");
        private static readonly Unity.Profiling.ProfilerMarker ResourceTokenRefreshMarker = new Unity.Profiling.ProfilerMarker("YC.MapResourceTokenRefresh");
        private static readonly Unity.Profiling.ProfilerMarker ResourceTokenSnapshotMarker = new Unity.Profiling.ProfilerMarker("YC.MapResourceTokenSnapshot");
        private static readonly Vector3 ResourceTokenIconScale = Vector3.one;
        private const float MapPlaneZ = 0f;
        private const float HotspotOverlayZ = 0f;
        private const float ScoreMarkerZ = -0.62f;
        private readonly MobileCityInteractionController controller;
        private readonly MapView view;
        private readonly MapCoordinateSpace mapCoordinateSpace;
        private readonly MapDisplayLayout mapDisplayLayout;
        private readonly MapVisualSpriteLibrary sprites;
        private readonly MapQueryService mapQuery;
        private readonly InfluenceService influenceService;
        private readonly Dictionary<string, LocationView> locationsById = new Dictionary<string, LocationView>();
        private readonly Dictionary<string, MapHotspot> hotspotsById = new Dictionary<string, MapHotspot>();
        private readonly Dictionary<string, SpriteRenderer> influenceSlotRenderers =
            new Dictionary<string, SpriteRenderer>();
        private readonly Dictionary<string, SpriteRenderer> influenceSlotBorderRenderers = new Dictionary<string, SpriteRenderer>();
        private readonly Dictionary<string, MapPieceVisual> influencePieceVisuals =
            new Dictionary<string, MapPieceVisual>();
        private readonly Dictionary<string, int> influenceSlotPreviewPlayerIds =
            new Dictionary<string, int>();
        private readonly Dictionary<string, MapHighlightPulse> influenceSlotPulses =
            new Dictionary<string, MapHighlightPulse>();
        private readonly Dictionary<string, MapHighlightPulse> influenceSlotEmptyPulses =
            new Dictionary<string, MapHighlightPulse>();
        private readonly Dictionary<string, MapPlacementFeedback> influenceSlotPlacementFeedbacks =
            new Dictionary<string, MapPlacementFeedback>();
        private readonly Dictionary<string, SpriteRenderer> resourceTokenRenderers = new Dictionary<string, SpriteRenderer>();
        private readonly Dictionary<string, SpriteRenderer> roadRenderers = new Dictionary<string, SpriteRenderer>();
        private readonly Stack<SpriteRenderer> availableRoadRenderers = new Stack<SpriteRenderer>();
        private readonly Dictionary<int, MapCityViewBinding> cityBindingsByPlayerId =
            new Dictionary<int, MapCityViewBinding>();
        private readonly Dictionary<int, MapScoreMarkerViewBinding> scoreMarkerBindings =
            new Dictionary<int, MapScoreMarkerViewBinding>();
        private readonly HashSet<string> highlightedLocationIds = new HashSet<string>();
        private readonly HashSet<string> highlightedInfluenceSlotIds = new HashSet<string>();

        public bool IsButtonInteractive(WorkflowHighlightTargetKind kind, string id)
        {
            if (view == null) return false;
            foreach (var button in view.Buttons)
                if (button.TargetKind == kind && button.TargetId == id) return button.IsInteractive;
            return false;
        }

        /// <summary>只消费可见区域实体；航道第零槽仅提供绘制位置，不改变物品容纳关系。</summary>
        public void RefreshRoadDisplay(ItemZoneStateView visibleItems)
        {
            var zones = new Dictionary<string, ZoneInstanceState>();
            if (visibleItems != null)
                foreach (var projected in visibleItems.Zones)
                    if (projected?.Zone != null) zones[projected.Zone.ZoneId] = projected.Zone;
            var visibleIds = new HashSet<string>();
            if (visibleItems != null)
                foreach (var item in visibleItems.Items)
                {
                    if (item == null || item.PhysicalKind != ItemPhysicalKind.Token ||
                        !zones.TryGetValue(item.ZoneId, out var roadZone) || roadZone.TemplateId != "core.zone.route_road" ||
                        roadZone.ParentKind != ZoneParentKind.Zone ||
                        !zones.TryGetValue(roadZone.ParentId, out var routeZone) || routeZone.TemplateId != "core.zone.map_route") continue;
                    var route = mapDisplayLayout.Routes.Find(value => value.RouteId == routeZone.LocalZoneId);
                    var slotId = InfluenceService.GetRouteSlotId(routeZone.LocalZoneId, 0);
                    MapButtonView anchor = null;
                    foreach (var button in view.Buttons)
                        if (button.TargetKind == WorkflowHighlightTargetKind.InfluenceSlot && button.TargetId == slotId)
                        { anchor = button; break; }
                    if (route == null || route.InfluenceSlots.Count == 0 || anchor == null || anchor.Image == null || anchor.Image.sprite == null)
                    {
                        Debug.LogError("公路缺少航道第零槽的地图显示配置：" + routeZone.LocalZoneId);
                        continue;
                    }
                    var sprite = ExternalContentRuntime.GetArtworkSprite("component", item.DefinitionId);
                    if (sprite == null)
                    {
                        Debug.LogError("公路物品缺少已登记的正式内容图：" + item.DefinitionId);
                        continue;
                    }
                    visibleIds.Add(item.ItemId);
                    if (!roadRenderers.TryGetValue(item.ItemId, out var renderer) || renderer == null)
                    {
                        renderer = availableRoadRenderers.Count > 0 ? availableRoadRenderers.Pop() :
                            Object.Instantiate(view.RoadTokenTemplate, view.RoadTokenTemplate.transform.parent, false);
                        renderer.gameObject.name = "RoadToken";
                        roadRenderers[item.ItemId] = renderer;
                    }
                    renderer.sprite = sprite;
                    renderer.transform.position = mapCoordinateSpace.ToWorldPosition(
                        route.NormalizedPosition + route.InfluenceSlots[0].Offset,
                        view.RoadTokenTemplate.transform.localPosition.z);
                    var height = anchor.Image.transform.TransformVector(Vector3.up * anchor.Image.sprite.bounds.size.y).magnitude *
                        view.RoadTokenHeightMultiplier;
                    var parent = renderer.transform.parent;
                    var horizontalScale = parent.TransformVector(Vector3.right).magnitude;
                    var verticalScale = parent.TransformVector(Vector3.up).magnitude;
                    renderer.transform.localScale = new Vector3(height / (sprite.bounds.size.y * horizontalScale),
                        height / (sprite.bounds.size.y * verticalScale), 1f);
                    renderer.gameObject.SetActive(true);
                }
            var removed = new List<string>();
            foreach (var pair in roadRenderers)
                if (!visibleIds.Contains(pair.Key)) removed.Add(pair.Key);
            foreach (var id in removed)
            {
                var renderer = roadRenderers[id];
                if (renderer != null)
                {
                    renderer.gameObject.SetActive(false);
                    renderer.sprite = null;
                    availableRoadRenderers.Push(renderer);
                }
                roadRenderers.Remove(id);
            }
        }

        public void ApplyHighlight(WorkflowHighlight highlight)
        {
            foreach (var city in cityBindingsByPlayerId.Values) city.Collider.enabled = false;
            if (highlight.TargetKind == WorkflowHighlightTargetKind.Location)
                highlightedLocationIds.Add(highlight.TargetId);
            if (highlight.TargetKind == WorkflowHighlightTargetKind.InfluenceSlot)
                highlightedInfluenceSlotIds.Add(highlight.TargetId);
            if (view == null) return;
            foreach (var button in view.Buttons)
                if (button.TargetKind == highlight.TargetKind && button.TargetId == highlight.TargetId)
                    button.SetState(true, highlight.State != WorkflowHighlightState.Available,
                        highlight.IsInteractive);
        }

        public void SetPendingButton(WorkflowHighlightTargetKind kind, string id)
        {
            if (view == null) return;
            foreach (var button in view.Buttons)
                if (button.TargetKind == kind && button.TargetId == id && button.IsInteractive)
                    button.SetState(true, true, true);
        }

        public MapViewPresenter(
            MobileCityInteractionController controller,
            MapView view,
            MapQueryService mapQuery,
            InfluenceService influenceService)
        {
            this.controller = controller;
            this.view = view;
            this.mapQuery = mapQuery;
            this.influenceService = influenceService;
            mapCoordinateSpace = view == null ? null : view.CoordinateSpace;
            mapDisplayLayout = mapCoordinateSpace == null ? null : mapCoordinateSpace.Layout;
            sprites = view == null ? null : view.SpriteLibrary;
        }

        public int HighlightedLocationCount
        {
            get { return highlightedLocationIds.Count; }
        }

        public bool HasAnyInteractiveHighlight
        {
            get
            {
                if (view == null) return false;
                foreach (var button in view.Buttons)
                    if (button != null && button.IsInteractive) return true;
                return false;
            }
        }

        public bool ContainsHighlightedLocation(string locationId)
        {
            return highlightedLocationIds.Contains(locationId);
        }

        public bool ContainsHighlightedInfluenceSlot(string slotId)
        {
            return highlightedInfluenceSlotIds.Contains(slotId);
        }

        public bool BuildViews(out string reason)
        {
            if (view == null || mapQuery == null || mapQuery.Map == null)
            {
                reason = "Map presenter requires a fixed MapView and map definition.";
                return false;
            }

            if (!view.Bind(controller, mapQuery.Map, out reason))
            {
                return false;
            }

            BuildLocationViews();
            BindFixedViews();
            reason = string.Empty;
            return true;
        }

        public void SetHighlighted(string locationId, Color color)
        {
            ApplyHighlight(new WorkflowHighlight(WorkflowHighlightTargetKind.Location,
                locationId, WorkflowHighlightSemantic.MoveTarget));
        }

        public void HighlightInfluenceSlot(string slotId)
        {
            ApplyHighlight(new WorkflowHighlight(WorkflowHighlightTargetKind.InfluenceSlot,
                slotId, WorkflowHighlightSemantic.DeployTarget));
        }

        public bool PreviewInfluenceSlot(string slotId, int playerId, GameState state)
        {
            SpriteRenderer renderer;
            MapPieceVisual pieceVisual;
            if (string.IsNullOrEmpty(slotId) ||
                playerId <= 0 ||
                state == null ||
                !influenceSlotRenderers.TryGetValue(slotId, out renderer) ||
                !influencePieceVisuals.TryGetValue(slotId, out pieceVisual) ||
                influenceService.FindInfluence(state, slotId) != null)
            {
                return false;
            }

            influenceSlotPreviewPlayerIds[slotId] = playerId;
            RefreshInfluenceSlotRenderer(
                state,
                renderer,
                pieceVisual,
                slotId,
                null,
                playerId);
            return true;
        }

        public void PlayLocationConfirmation(string locationId)
        {
            MapHotspot hotspot;
            if (hotspotsById.TryGetValue(locationId, out hotspot))
            {
                hotspot.PlayPlacementFeedback();
            }
        }

        public void PlayInfluenceSlotConfirmation(string slotId)
        {
            MapPlacementFeedback feedback;
            if (influenceSlotPlacementFeedbacks.TryGetValue(slotId, out feedback))
            {
                feedback.Play();
            }
        }

        public void ClearHighlights()
        {
            if (view != null)
                foreach (var button in view.Buttons) button.SetState(false, false, false);
            highlightedLocationIds.Clear();
            highlightedInfluenceSlotIds.Clear();
            foreach (var pair in influenceSlotPreviewPlayerIds)
            {
                MapPieceVisual preview;
                if (influencePieceVisuals.TryGetValue(pair.Key, out preview))
                {
                    preview.SetGhosted(false);
                    preview.SetVisible(false);
                }
            }
            influenceSlotPreviewPlayerIds.Clear();
            foreach (var pair in hotspotsById)
            {
                pair.Value.SetHighlighted(false);
            }
            foreach (var pair in influenceSlotBorderRenderers)
            {
                SetInfluenceSlotBorderVisible(pair.Key, false);
            }
            foreach (var pair in influenceSlotRenderers)
            {
                pair.Value.enabled = false;
            }
        }

        public void ApplyDebugHotspotHighlights(bool debugClicks)
        {
            // 调试模式也不能重新启用已替代的热点图像和输入。
        }

        public void RefreshCityViewsFromState(GameState state, int localPlayerId)
        {
            foreach (var pair in cityBindingsByPlayerId)
            {
                pair.Value.Renderer.gameObject.SetActive(false);
            }

            if (state == null)
            {
                return;
            }

            for (var i = 0; i < state.Players.Count; i++)
            {
                var player = state.Players[i];
                if (string.IsNullOrEmpty(player.CityLocationId))
                {
                    continue;
                }

                MoveCityView(player.PlayerId, player.CityLocationId, state, localPlayerId);
            }
        }

        public void MoveCityView(int playerId, string locationId, GameState state, int localPlayerId)
        {
            LocationView view;
            if (!locationsById.TryGetValue(locationId, out view))
            {
                return;
            }

            MapCityViewBinding cityBinding;
            if (!cityBindingsByPlayerId.TryGetValue(playerId, out cityBinding))
            {
                Debug.LogError("Map view has no city pool entry for player " + playerId + ".", controller);
                return;
            }

            cityBinding.Renderer.transform.position = ToWorldPosition(view.NormalizedPosition, MapPlaneZ);
            cityBinding.Renderer.enabled = false;
            cityBinding.PieceVisual.SetPlayerColor(GetPlayerColor(state, playerId, 1f));
            cityBinding.PieceVisual.SetVisible(true);
            cityBinding.Collider.enabled = playerId == localPlayerId && !HasVisibleMapButtons();
            cityBinding.Renderer.gameObject.SetActive(true);
        }

        private bool HasVisibleMapButtons()
        {
            if (view == null) return false;
            foreach (var button in view.Buttons)
                if (button.Image.enabled) return true;
            return false;
        }

        public void RefreshResourceTokenDisplay(GameState state)
        {
            using (ResourceTokenRefreshMarker.Auto())
            {
                foreach (var pair in resourceTokenRenderers)
                {
                    pair.Value.enabled = false;
                    pair.Value.gameObject.SetActive(false);
                }

                if (state == null || state.Map == null)
                {
                    return;
                }

                ResourceTokenState[] tokens;
                using (ResourceTokenSnapshotMarker.Auto())
                {
                    tokens = state.Map.ResourceTokens.ToArray();
                }

                for (var i = 0; i < tokens.Length; i++)
                {
                    var token = tokens[i];
                    SpriteRenderer renderer;
                    if (!resourceTokenRenderers.TryGetValue(token.LocationId, out renderer))
                    {
                        continue;
                    }

                    Sprite sprite;
                    if (!sprites.TryGetResourceTokenSprite(token.ResourceType, token.Amount, out sprite))
                    {
                        continue;
                    }

                    renderer.sprite = sprite;
                    renderer.color = Color.white;
                    renderer.transform.localScale = ResourceTokenIconScale;
                    renderer.enabled = true;
                    renderer.gameObject.SetActive(true);
                }
            }
        }

        public void RefreshInfluenceDisplay(
            GameState state,
            bool hasPendingDispatchFirstMove,
            string pendingDispatchFirstSourceSlotId,
            string pendingDispatchFirstTargetSlotId)
        {
            using (InfluenceRefreshMarker.Auto())
            {
                if (state == null || influenceService == null)
                {
                    return;
                }

                InfluencePlacement[] placements;
                using (InfluenceSnapshotMarker.Auto())
                {
                    placements = state.Map.Influences.ToArray();
                }

                foreach (var pair in influenceSlotRenderers)
                {
                    var slotId = pair.Key;
                    var placement = FindDisplayedInfluence(
                        state,
                        placements,
                        slotId,
                        hasPendingDispatchFirstMove,
                        pendingDispatchFirstSourceSlotId,
                        pendingDispatchFirstTargetSlotId);
                    int previewPlayerId;
                    influenceSlotPreviewPlayerIds.TryGetValue(slotId, out previewPlayerId);
                    SetInfluenceSlotBorderVisible(slotId, highlightedInfluenceSlotIds.Contains(slotId));
                    RefreshInfluenceSlotRenderer(
                        state,
                        pair.Value,
                        influencePieceVisuals[slotId],
                        slotId,
                        placement,
                        previewPlayerId);
                }
            }
        }

        public void RefreshScoreTrackDisplay(GameState state)
        {
            RequireScoreTrackLayout();
            foreach (var pair in scoreMarkerBindings)
            {
                pair.Value.Renderer.gameObject.SetActive(false);
            }

            if (state == null)
            {
                return;
            }

            var markerCountsByScore = new Dictionary<int, int>();
            for (var i = 0; i < state.Players.Count; i++)
            {
                var player = state.Players[i];
                if (player == null || !player.HasScoreTrackMarker)
                {
                    continue;
                }

                var trackScore = ScoreTrackService.ClampToTrack(player.Score);
                int markerCount;
                markerCountsByScore.TryGetValue(trackScore, out markerCount);
                markerCountsByScore[trackScore] = markerCount + 1;
            }

            var markerIndexesByScore = new Dictionary<int, int>();
            for (var i = 0; i < state.Players.Count; i++)
            {
                var player = state.Players[i];
                if (player == null || !player.HasScoreTrackMarker)
                {
                    continue;
                }

                var trackScore = ScoreTrackService.ClampToTrack(player.Score);
                int markerIndex;
                markerIndexesByScore.TryGetValue(trackScore, out markerIndex);
                markerIndexesByScore[trackScore] = markerIndex + 1;

                var normalizedPosition = mapDisplayLayout.GetScoreTrackNormalizedPosition(trackScore) +
                                         mapDisplayLayout.GetScoreMarkerOffset(
                                             markerIndex,
                                             markerCountsByScore[trackScore]);
                MapScoreMarkerViewBinding binding;
                if (!scoreMarkerBindings.TryGetValue(player.PlayerId, out binding))
                {
                    Debug.LogError("Map view has no score marker pool entry for player " + player.PlayerId + ".", controller);
                    continue;
                }
                binding.Renderer.transform.position = ToWorldPosition(normalizedPosition, ScoreMarkerZ);
                binding.Renderer.enabled = false;
                binding.BorderRenderer.enabled = false;
                binding.PieceVisual.SetPlayerColor(GetPlayerColor(state, player.PlayerId, 1f));
                binding.PieceVisual.SetVisible(true);
                binding.Renderer.gameObject.SetActive(true);
            }
        }

        private void RequireScoreTrackLayout()
        {
            string reason = null;
            if (mapDisplayLayout == null || mapQuery == null || mapQuery.Map == null ||
                !string.Equals(
                    mapDisplayLayout.MapId,
                    mapQuery.Map.MapId,
                    System.StringComparison.Ordinal) ||
                !mapDisplayLayout.TryValidateScoreTrack(out reason))
            {
                throw new System.InvalidOperationException(
                    "MapViewPresenter 缺少与当前地图匹配的有效计分轨迹布局：" +
                    (mapDisplayLayout == null
                        ? "MapDisplayLayout 引用为空。"
                        : reason ?? "MapId 不匹配。"));
            }
        }

        public Vector2 ToNormalizedMapPosition(Vector3 worldPosition)
        {
            return mapCoordinateSpace == null
                ? Vector2.zero
                : mapCoordinateSpace.ToNormalizedPosition(worldPosition);
        }

        private void BindFixedViews()
        {
            hotspotsById.Clear();
            resourceTokenRenderers.Clear();
            influenceSlotRenderers.Clear();
            influenceSlotBorderRenderers.Clear();
            influencePieceVisuals.Clear();
            influenceSlotPreviewPlayerIds.Clear();
            influenceSlotPulses.Clear();
            influenceSlotEmptyPulses.Clear();
            influenceSlotPlacementFeedbacks.Clear();
            cityBindingsByPlayerId.Clear();
            scoreMarkerBindings.Clear();

            for (var i = 0; i < view.Locations.Count; i++)
            {
                var binding = view.Locations[i];
                var location = locationsById[binding.LocationId];
                binding.Hotspot.transform.position = ToWorldPosition(
                    mapDisplayLayout.Locations.Find(item => item.LocationId == binding.LocationId).ButtonPosition,
                    HotspotOverlayZ);
                binding.Hotspot.Renderer.sprite = sprites.Hotspot;
                binding.Hotspot.SetColor(new Color(0.25f, 0.95f, 0.45f, 0f));
                foreach (var collider in binding.Hotspot.GetComponents<Collider2D>()) collider.enabled = false;
                hotspotsById.Add(binding.LocationId, binding.Hotspot);
            }

            var resourceDefinitions = mapCoordinateSpace.Layout.CreateResourcePointDefinitions();
            var resourcesById = new Dictionary<string, MapResourcePointDisplayDefinition>();
            for (var i = 0; i < resourceDefinitions.Count; i++)
            {
                resourcesById.Add(resourceDefinitions[i].LocationId, resourceDefinitions[i]);
            }
            for (var i = 0; i < view.ResourceTokens.Count; i++)
            {
                var binding = view.ResourceTokens[i];
                var renderer = binding.Renderer;
                renderer.transform.position = ToWorldPosition(
                    resourcesById[binding.LocationId].ResourceTokenPosition,
                    MapPlaneZ);
                renderer.transform.localScale = Vector3.one;
                renderer.sprite = sprites.EmptyInfluenceSlot;
                renderer.color = new Color(0.25f, 0.95f, 0.45f, 0.65f);
                renderer.enabled = false;
                renderer.gameObject.SetActive(false);
                resourceTokenRenderers.Add(binding.LocationId, renderer);
            }

            var influenceDefinitions = BuildInfluenceDefinitionsBySlotId();
            for (var i = 0; i < view.InfluenceSlots.Count; i++)
            {
                var binding = view.InfluenceSlots[i];
                var presentation = influenceDefinitions[binding.SlotId];
                var definition = presentation.Display;
                binding.Renderer.transform.position = ToWorldPosition(
                    definition.NormalizedPosition,
                    presentation.LocalZ);
                binding.Renderer.transform.localScale = Vector3.one * definition.Size;
                binding.Renderer.sprite = sprites.EmptyInfluenceSlot;
                binding.Renderer.enabled = false;
                binding.Renderer.color = new Color(0.25f, 0.95f, 0.45f, 0.65f);
                binding.Collider.radius = definition.ColliderRadius;
                binding.Collider.enabled = false;
                binding.PieceVisual.SetVisible(false);
                binding.BorderRenderer.sprite = sprites.MovableInfluenceBorder;
                binding.BorderRenderer.color = UiTheme.CyanAccent;
                binding.BorderPulse.SetHighlighted(false);
                var emptyPulse = binding.Renderer.GetComponent<MapHighlightPulse>();
                if (emptyPulse == null)
                {
                    emptyPulse = binding.Renderer.gameObject.AddComponent<MapHighlightPulse>();
                }
                string pulseReason;
                if (!emptyPulse.BindWithDuration(
                        binding.Renderer,
                        MapHotspot.HighlightPulseDuration,
                        out pulseReason,
                        true))
                {
                    throw new System.InvalidOperationException(pulseReason);
                }
                influenceSlotRenderers.Add(binding.SlotId, binding.Renderer);
                influenceSlotBorderRenderers.Add(binding.SlotId, binding.BorderRenderer);
                influencePieceVisuals.Add(binding.SlotId, binding.PieceVisual);
                influenceSlotPulses.Add(binding.SlotId, binding.BorderPulse);
                influenceSlotEmptyPulses.Add(binding.SlotId, emptyPulse);
                influenceSlotPlacementFeedbacks.Add(binding.SlotId, binding.PlacementFeedback);
            }

            for (var i = 0; i < view.CityPool.Count; i++)
            {
                var binding = view.CityPool[i];
                binding.Renderer.sprite = sprites.MobileCity;
                binding.Renderer.enabled = false;
                binding.Renderer.transform.localScale = Vector3.one;
                binding.PieceVisual.SetVisible(false);
                binding.Renderer.gameObject.SetActive(false);
                cityBindingsByPlayerId.Add(binding.PlayerId, binding);
            }

            for (var i = 0; i < view.ScoreMarkerPool.Count; i++)
            {
                var binding = view.ScoreMarkerPool[i];
                binding.Renderer.sprite = sprites.ScoreMarker;
                binding.BorderRenderer.sprite = sprites.ScoreMarkerBorder;
                binding.Renderer.enabled = false;
                binding.BorderRenderer.enabled = false;
                binding.PieceVisual.SetVisible(false);
                binding.Renderer.gameObject.SetActive(false);
                scoreMarkerBindings.Add(binding.PlayerId, binding);
            }
        }

        private Dictionary<string, InfluenceSlotPresentation> BuildInfluenceDefinitionsBySlotId()
        {
            var result = new Dictionary<string, InfluenceSlotPresentation>();
            var resourceDefinitions = mapCoordinateSpace.Layout.CreateResourcePointDefinitions();
            for (var i = 0; i < resourceDefinitions.Count; i++)
            {
                var definition = resourceDefinitions[i];
                for (var slotIndex = 0; slotIndex < definition.InfluenceSlots.Count; slotIndex++)
                {
                    result.Add(
                        InfluenceService.GetLocationSlotId(definition.LocationId, slotIndex),
                        new InfluenceSlotPresentation(definition.InfluenceSlots[slotIndex], MapPlaneZ));
                }
            }

            var routeDefinitions = mapCoordinateSpace.Layout.CreateRouteDefinitions();
            for (var i = 0; i < routeDefinitions.Count; i++)
            {
                var definition = routeDefinitions[i];
                for (var slotIndex = 0; slotIndex < definition.InfluenceSlots.Count; slotIndex++)
                {
                    result.Add(
                        InfluenceService.GetRouteSlotId(definition.RouteId, slotIndex),
                        new InfluenceSlotPresentation(definition.InfluenceSlots[slotIndex], MapPlaneZ));
                }
            }

            return result;
        }

        private sealed class InfluenceSlotPresentation
        {
            public readonly MapInfluenceSlotDisplayDefinition Display;
            public readonly float LocalZ;

            public InfluenceSlotPresentation(MapInfluenceSlotDisplayDefinition display, float localZ)
            {
                Display = display;
                LocalZ = localZ;
            }
        }

        private void RefreshInfluenceSlotRenderer(
            GameState state,
            SpriteRenderer renderer,
            MapPieceVisual pieceVisual,
            string slotId,
            InfluencePlacement placement,
            int previewPlayerId)
        {
            if (placement != null)
            {
                renderer.sprite = sprites.EmptyInfluenceSlot;
                renderer.enabled = false;
                pieceVisual.SetGhosted(false);
                pieceVisual.SetPlayerColor(state.ItemZones?.Items.Exists(i => i.ItemId == placement.InfluenceId) == true
                    ? CubeColorResolver.Resolve(state, placement.InfluenceId) : GetPlayerColor(state, placement.PlayerId, 1f));
                pieceVisual.SetVisible(true);
            }
            else if (previewPlayerId > 0)
            {
                renderer.sprite = sprites.EmptyInfluenceSlot;
                renderer.enabled = false;
                pieceVisual.SetGhosted(true);
                // 临时支付沿用玩家阵营色，提亮并保持半透明。
                var previewColor = Color.Lerp(GetPlayerColor(state, previewPlayerId, 1f), Color.white, 0.35f);
                previewColor.a = 0.5f;
                pieceVisual.SetPlayerColor(previewColor);
                pieceVisual.SetVisible(true);
            }
            else
            {
                renderer.sprite = sprites.EmptyInfluenceSlot;
                renderer.enabled = false;
                renderer.color = GetPlayerColor(state, state.CurrentPlayerId, 1f);
                pieceVisual.SetGhosted(false);
                pieceVisual.SetVisible(false);
            }
        }

        private InfluencePlacement FindDisplayedInfluence(
            GameState state,
            IReadOnlyList<InfluencePlacement> placements,
            string slotId,
            bool hasPendingDispatchFirstMove,
            string pendingDispatchFirstSourceSlotId,
            string pendingDispatchFirstTargetSlotId)
        {
            if (hasPendingDispatchFirstMove)
            {
                if (slotId == pendingDispatchFirstSourceSlotId)
                {
                    return null;
                }

                if (slotId == pendingDispatchFirstTargetSlotId)
                {
                    return influenceService.FindInfluence(state, pendingDispatchFirstSourceSlotId, placements);
                }
            }

            return influenceService.FindInfluence(state, slotId, placements);
        }

        private void SetInfluenceSlotBorderVisible(string slotId, bool visible)
        {
            MapHighlightPulse pulse;
            if (influenceSlotPulses.TryGetValue(slotId, out pulse) && pulse != null)
            {
                pulse.SetHighlighted(false);
            }
            MapHighlightPulse emptyPulse;
            if (influenceSlotEmptyPulses.TryGetValue(slotId, out emptyPulse) && emptyPulse != null)
            {
                emptyPulse.SetHighlighted(false);
            }
        }

        private Color GetPlayerColor(GameState state, int playerId, float alpha)
        {
            var player = state == null ? null : state.FindPlayer(playerId);
            if (player == null)
            {
                return Color.white;
            }

            return UiTheme.GetPlayerColor(player.Color, alpha);
        }

        private Vector3 ToWorldPosition(Vector2 normalizedPosition, float z)
        {
            return mapCoordinateSpace == null
                ? new Vector3(normalizedPosition.x, normalizedPosition.y, z)
                : mapCoordinateSpace.ToWorldPosition(normalizedPosition, z);
        }

        private void BuildLocationViews()
        {
            locationsById.Clear();
            var locations = mapCoordinateSpace.Layout.Locations;
            for (var i = 0; i < locations.Count; i++)
            {
                var location = locations[i];
                if (location != null && !string.IsNullOrEmpty(location.LocationId))
                {
                    AddLocation(location.LocationId, location.NormalizedPosition);
                }
            }
        }

        private void AddLocation(string locationId, Vector2 normalizedPosition)
        {
            locationsById[locationId] = new LocationView(normalizedPosition);
        }

        private sealed class LocationView
        {
            public readonly Vector2 NormalizedPosition;

            public LocationView(Vector2 normalizedPosition)
            {
                NormalizedPosition = normalizedPosition;
            }
        }
    }
}
