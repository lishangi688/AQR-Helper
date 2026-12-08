using System;
using System.Collections.Generic;
using System.IO;
using AQRLiteHelper.Bridge;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace AQRLiteHelper.Overlay
{
    /// <summary>
    /// Modal level picker shown when a download contains several .adofai files.
    /// Lives on its own canvas (the progress card never takes input). Click a row,
    /// press 1-9 for a row, Enter for the recommended one, or Esc to cancel.
    /// </summary>
    internal sealed partial class DownloadOverlay
    {
        private const float PickerWidth = 640f;
        private const float PickerPadding = 20f;
        private const float PickerHeaderHeight = 84f;
        private const float PickerRowHeight = 40f;
        private const float PickerRowSpacing = 6f;
        private const int PickerVisibleRows = 7;
        private const float PickerFooterHeight = 52f;

        private static readonly Color BackdropColor = new Color(0f, 0f, 0f, 0.55f);
        private static readonly Color RowColor = new Color(1f, 1f, 1f, 0.06f);
        private static readonly Color RecommendedRowColor = new Color(0.96f, 0.45f, 0.71f, 0.22f);

        private GameObject _pickerRoot = null!;
        private CanvasGroup _pickerGroup = null!;
        private RectTransform _pickerPanel = null!;
        private RawImage _pickerDifficulty = null!;
        private Text _pickerTitle = null!;
        private Text _pickerCount = null!;
        private RectTransform _pickerViewport = null!;
        private RectTransform _pickerContent = null!;
        private ScrollRect _pickerScroll = null!;
        private RectTransform _pickerFooter = null!;
        private string _pickerRequestId = string.Empty;
        private bool _pickerVisible;

        private void BuildPicker()
        {
            _pickerRoot = new GameObject("AQRHelper Level Picker");
            DontDestroyOnLoad(_pickerRoot);
            var canvas = _pickerRoot.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32001;
            var scaler = _pickerRoot.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            _pickerRoot.AddComponent<GraphicRaycaster>();
            _pickerGroup = _pickerRoot.AddComponent<CanvasGroup>();

            // Full-screen backdrop: dims the game and swallows clicks meant for it.
            var backdrop = CreateRect("Backdrop", _pickerRoot.transform);
            Stretch(backdrop);
            var backdropImage = backdrop.gameObject.AddComponent<Image>();
            backdropImage.color = BackdropColor;

            _pickerPanel = CreateRect("Panel", _pickerRoot.transform);
            _pickerPanel.anchorMin = _pickerPanel.anchorMax = _pickerPanel.pivot = new Vector2(0.5f, 0.5f);
            AddImage(_pickerPanel, PanelOpaqueColor, SpriteRadius / 14f).raycastTarget = true;

            var icon = CreateRect("Difficulty", _pickerPanel);
            Place(icon, PickerPadding, PickerPadding, 64f, 64f);
            _pickerDifficulty = icon.gameObject.AddComponent<RawImage>();
            _pickerDifficulty.raycastTarget = false;

            var textLeft = PickerPadding + 64f + 16f;
            var textWidth = PickerWidth - textLeft - PickerPadding;
            _pickerTitle = CreateText(_pickerPanel, "Title", textLeft, PickerPadding, textWidth, 32f, 22, Color.white, FontStyle.Bold);
            _pickerCount = CreateText(_pickerPanel, "Count", textLeft, PickerPadding + 34f, textWidth, 22f, 14, MutedColor);

            _pickerViewport = CreateRect("Viewport", _pickerPanel);
            _pickerViewport.gameObject.AddComponent<RectMask2D>();
            // Transparent graphic so scroll-wheel events over gaps reach the ScrollRect.
            _pickerViewport.gameObject.AddComponent<Image>().color = Color.clear;

            _pickerContent = CreateRect("Content", _pickerViewport);
            _pickerContent.anchorMin = new Vector2(0f, 1f);
            _pickerContent.anchorMax = new Vector2(1f, 1f);
            _pickerContent.pivot = new Vector2(0.5f, 1f);

            _pickerScroll = _pickerViewport.gameObject.AddComponent<ScrollRect>();
            _pickerScroll.viewport = _pickerViewport;
            _pickerScroll.content = _pickerContent;
            _pickerScroll.horizontal = false;
            _pickerScroll.movementType = ScrollRect.MovementType.Clamped;
            _pickerScroll.scrollSensitivity = 30f;

            _pickerFooter = CreateRect("Footer", _pickerPanel);
            var hint = CreateText(_pickerFooter, "Hint", 0f, 12f, PickerWidth - PickerPadding * 2f - 110f, 28f, 13, MutedColor);
            hint.text = "点击选择 · 数字键 1-9 · Enter 打开推荐 · Esc 取消";
            var cancel = CreateButton(_pickerFooter, "Cancel", PickerWidth - PickerPadding * 2f - 100f, 8f, 100f, 36f, RowColor);
            cancel.onClick.AddListener(CancelPicker);
            CreateText((RectTransform)cancel.transform, "Label", 0f, 0f, 100f, 36f, 15, Color.white, FontStyle.Normal, TextAnchor.MiddleCenter)
                .text = "取消";

            _pickerGroup.alpha = 0f;
            _pickerRoot.SetActive(false);
        }

        private void ShowPicker(OverlaySnapshot snapshot)
        {
            var difficulty = GradeIcons.GetDifficulty(snapshot.Difficulty);
            _pickerDifficulty.texture = difficulty;
            _pickerDifficulty.enabled = difficulty != null;
            string? titleCache = null;
            SetEllipsized(_pickerTitle, ref titleCache, string.IsNullOrWhiteSpace(snapshot.Title) ? $"关卡 {snapshot.LevelId}" : snapshot.Title);
            _pickerCount.text = $"找到 {snapshot.Candidates.Count} 个谱面文件，请选择要打开的：";

            if (snapshot.RequestId != _pickerRequestId)
            {
                _pickerRequestId = snapshot.RequestId;
                RebuildPickerRows(snapshot.Candidates);
            }

            if (_pickerVisible)
            {
                return;
            }

            _pickerVisible = true;
            _pickerRoot.SetActive(true);
            _pickerGroup.interactable = true;
            _pickerGroup.blocksRaycasts = true;
            GameInputGuard.Blocking = true;
            ClearUiSelection();
        }

        /// <summary>
        /// A game button that still has keyboard focus would receive Unity's Submit on
        /// Enter as well as the picker's shortcut. Focus stays cleared while the picker
        /// is open, so Enter has a single handler. It is deliberately not restored on
        /// close: the same key press could then land on the restored button.
        /// </summary>
        private static void ClearUiSelection()
        {
            var eventSystem = EventSystem.current;
            if (eventSystem != null && eventSystem.currentSelectedGameObject != null && !eventSystem.alreadySelecting)
            {
                eventSystem.SetSelectedGameObject(null);
            }
        }

        private void HidePicker()
        {
            if (!_pickerVisible)
            {
                return;
            }

            _pickerVisible = false;
            _pickerGroup.interactable = false;
            _pickerGroup.blocksRaycasts = false;
            GameInputGuard.Blocking = false;
        }

        private void RebuildPickerRows(IReadOnlyList<LevelCandidate> candidates)
        {
            for (var i = _pickerContent.childCount - 1; i >= 0; i--)
            {
                Destroy(_pickerContent.GetChild(i).gameObject);
            }

            var rowWidth = PickerWidth - PickerPadding * 2f;
            for (var i = 0; i < candidates.Count; i++)
            {
                var index = i;
                var candidate = candidates[i];
                var recommended = i == 0;
                var row = CreateButton(_pickerContent, $"Row{i + 1}", 0f, i * (PickerRowHeight + PickerRowSpacing),
                    rowWidth, PickerRowHeight, recommended ? RecommendedRowColor : RowColor);
                row.onClick.AddListener(() => ChoosePickerRow(index));
                var rowRect = (RectTransform)row.transform;

                CreateText(rowRect, "Index", 12f, 0f, 24f, PickerRowHeight, 15, recommended ? AccentColor : MutedColor, FontStyle.Bold)
                    .text = i < 9 ? (i + 1).ToString() : string.Empty;
                var tagWidth = recommended ? 48f : 0f;
                var pathWidth = rowWidth - 44f - tagWidth - 96f - 12f;
                string? pathCache = null;
                SetEllipsized(CreateText(rowRect, "Path", 44f, 0f, pathWidth, PickerRowHeight, 15, Color.white),
                    ref pathCache, candidate.RelativePath.Replace('\\', '/'));
                if (recommended)
                {
                    CreateText(rowRect, "Tag", 44f + pathWidth, 0f, tagWidth, PickerRowHeight, 13, AccentColor, FontStyle.Bold, TextAnchor.MiddleCenter)
                        .text = "推荐";
                }

                CreateText(rowRect, "Size", rowWidth - 12f - 96f, 0f, 96f, PickerRowHeight, 14, MutedColor, FontStyle.Normal, TextAnchor.MiddleRight)
                    .text = FormatSize(candidate.Size);
            }

            var contentHeight = candidates.Count * PickerRowHeight + Math.Max(0, candidates.Count - 1) * PickerRowSpacing;
            _pickerContent.sizeDelta = new Vector2(0f, contentHeight);
            _pickerContent.anchoredPosition = Vector2.zero;

            var visibleRows = Mathf.Clamp(candidates.Count, 1, PickerVisibleRows);
            var listHeight = visibleRows * PickerRowHeight + (visibleRows - 1) * PickerRowSpacing;
            Place(_pickerViewport, PickerPadding, PickerPadding + PickerHeaderHeight, rowWidth, listHeight);
            Place(_pickerFooter, PickerPadding, PickerPadding + PickerHeaderHeight + listHeight, rowWidth, PickerFooterHeight);
            _pickerPanel.sizeDelta = new Vector2(PickerWidth, PickerPadding * 1.5f + PickerHeaderHeight + listHeight + PickerFooterHeight);
            _pickerScroll.verticalNormalizedPosition = 1f;
        }

        /// <summary>Fades the picker, keeps an EventSystem available and handles keyboard shortcuts.</summary>
        private void UpdatePicker()
        {
            if (!_pickerRoot.activeSelf)
            {
                return;
            }

            _pickerGroup.alpha = Mathf.MoveTowards(_pickerGroup.alpha, _pickerVisible ? 1f : 0f, Time.unscaledDeltaTime * FadeSpeed);
            if (!_pickerVisible)
            {
                if (_pickerGroup.alpha <= 0f)
                {
                    _pickerRoot.SetActive(false);
                }

                return;
            }

            // Buttons need an EventSystem; scenes normally have one, but not all of them.
            if (EventSystem.current == null)
            {
                var eventSystem = new GameObject("AQRHelper EventSystem");
                eventSystem.AddComponent<EventSystem>();
                eventSystem.AddComponent<StandaloneInputModule>();
            }

            ClearUiSelection();

            var count = Math.Min(9, _snapshot.Candidates.Count);
            for (var i = 0; i < count; i++)
            {
                if (Input.GetKeyDown(KeyCode.Alpha1 + i) || Input.GetKeyDown(KeyCode.Keypad1 + i))
                {
                    ChoosePickerRow(i);
                    return;
                }
            }

            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
            {
                ChoosePickerRow(0);
            }
            else if (Input.GetKeyDown(KeyCode.Escape))
            {
                CancelPicker();
            }
        }

        private void ChoosePickerRow(int index)
        {
            var snapshot = _snapshot;
            var selection = snapshot.Selection;
            if (!_pickerVisible || snapshot.Phase != OverlayPhase.Selecting || selection == null
                || index >= selection.Candidates.Count)
            {
                return;
            }

            // The selection publishes the outcome, which moves the card to Opening or Error.
            HidePicker();
            selection.Choose(selection.Candidates[index]);
        }

        private void CancelPicker()
        {
            var selection = _snapshot.Selection;
            if (!_pickerVisible || selection == null)
            {
                return;
            }

            HidePicker();
            selection.Cancel();
        }

        private Button CreateButton(RectTransform parent, string name, float left, float top, float width, float height, Color color)
        {
            var rect = CreateRect(name, parent);
            Place(rect, left, top, width, height);
            var image = AddImage(rect, color, SpriteRadius / 8f);
            image.raycastTarget = true;
            var button = rect.gameObject.AddComponent<Button>();
            button.targetGraphic = image;
            var colors = button.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(1.6f, 1.6f, 1.6f, 1.6f);
            colors.pressedColor = new Color(2f, 2f, 2f, 2f);
            colors.selectedColor = Color.white;
            colors.colorMultiplier = 1f;
            colors.fadeDuration = 0.08f;
            button.colors = colors;
            button.navigation = new Navigation { mode = Navigation.Mode.None };
            return button;
        }

        private void DestroyPicker()
        {
            GameInputGuard.Blocking = false;
            if (_pickerRoot != null)
            {
                Destroy(_pickerRoot);
            }
        }
    }
}
