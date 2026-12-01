using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using System;

namespace YC.Presentation
{
    public sealed class GameBoxTokenItemView : MonoBehaviour, IPointerClickHandler
    {
        [SerializeField] private Image artwork;
        [SerializeField] private Text count;
        [SerializeField] private Text missingArtwork;
        [SerializeField] private string countFormat = "×{0}";
        public Sprite Artwork => artwork.sprite;
        private Action inspect;
        public void Render(Sprite sprite, int quantity, Action onInspect = null)
        {
            artwork.sprite = sprite; artwork.enabled = sprite != null; artwork.preserveAspect = true;
            missingArtwork.gameObject.SetActive(sprite == null);
            count.text = string.Format(countFormat,quantity);
            inspect = onInspect;
            artwork.raycastTarget = count.raycastTarget = missingArtwork.raycastTarget = inspect != null;
        }
        public void OnPointerClick(PointerEventData data)
        {
            if (data.button == PointerEventData.InputButton.Left && !data.dragging) inspect?.Invoke();
        }
    }
}
