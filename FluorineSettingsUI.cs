using System;
using System.Collections;
using System.Collections.Generic;
using SFS.Translations;
using SFS.UI;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using SfsAudioSettings = SFS.Audio.AudioSettings;
using UnityObject = UnityEngine.Object;

namespace Fluorine
{
    /// <summary>
    /// Injects an independent "Fluorine Chatter" volume slider into SFS's persistent Settings menu
    /// directly below the built-in Music slider without coupling to Sound or Music settings.
    /// </summary>
    public static class FluorineSettingsUI
    {
        private const string RowName = "Fluorine Chatter Volume";
        private const string RowLabel = "Fluorine Chatter";

        /// <summary>
        /// Waits until SFS's persistent AudioSettings sliders exist, then clones and wires the chatter slider row.
        /// </summary>
        public static IEnumerator WaitAndInject(ChatterPlayer player, FluorineSettings settings)
        {
            float waited = 0f;
            while (SfsAudioSettings.main == null ||
                   SfsAudioSettings.main.musicSliderPC == null ||
                   SfsAudioSettings.main.soundSliderPC == null)
            {
                if (waited >= 30f)
                {
                    Debug.LogWarning("[Fluorine] Timed out waiting for SFS AudioSettings sliders; Settings UI slider not injected.");
                    yield break;
                }
                waited += Time.unscaledDeltaTime;
                yield return null;
            }

            // Wait one extra frame so AudioSettings.Start() and TranslationSelector.Start() complete first.
            yield return null;

            InjectRow(player, settings);
        }

        private static void InjectRow(ChatterPlayer player, FluorineSettings settings)
        {
            Transform soundTf = SfsAudioSettings.main.soundSliderPC.transform;
            Transform musicTf = SfsAudioSettings.main.musicSliderPC.transform;

            Transform lca = FindLowestCommonAncestor(soundTf, musicTf);
            if (lca == null)
            {
                Debug.LogWarning("[Fluorine] Could not locate common parent for Sound and Music sliders.");
                return;
            }

            if (lca.Find(RowName) != null)
            {
                return;
            }

            Transform soundRow = GetDirectChildContaining(lca, soundTf);
            Transform musicRow = GetDirectChildContaining(lca, musicTf);
            if (soundRow == null || musicRow == null || soundRow == musicRow)
            {
                Debug.LogWarning("[Fluorine] Could not isolate distinct Sound and Music rows in Settings menu.");
                return;
            }

            GameObject clone = UnityObject.Instantiate(musicRow.gameObject, lca);
            clone.name = RowName;
            clone.transform.SetSiblingIndex(musicRow.GetSiblingIndex() + 1);

            // Remove TranslationSelector so SFS language updates never overwrite the label back to "Music".
            foreach (TranslationSelector selector in clone.GetComponentsInChildren<TranslationSelector>(true))
            {
                UnityObject.DestroyImmediate(selector);
            }

            TMP_Text valueText = null;
            string suffix = "%";
            float multiplier = 100f;

            SliderText sliderText = clone.GetComponentInChildren<SliderText>(true);
            if (sliderText != null)
            {
                valueText = sliderText.sliderTextField;
                if (!string.IsNullOrEmpty(sliderText.addAfterValue))
                {
                    suffix = sliderText.addAfterValue;
                }
                if (sliderText.valueMultiplier > 0f)
                {
                    multiplier = sliderText.valueMultiplier;
                }
                UnityObject.DestroyImmediate(sliderText);
            }

            Slider slider = clone.GetComponentInChildren<Slider>(true);
            if (slider == null)
            {
                Debug.LogWarning("[Fluorine] Cloned row does not contain a UnityEngine.UI.Slider.");
                UnityObject.DestroyImmediate(clone);
                return;
            }

            // Replace SliderEvent completely so serialized UnityEvents pointing at AudioSettings.OnMusicChange are cleared.
            slider.onValueChanged = new Slider.SliderEvent();
            slider.minValue = 0f;
            slider.maxValue = 1f;
            slider.wholeNumbers = false;
            slider.SetValueWithoutNotify(settings.Volume);

            UpdateLabelTexts(clone, valueText, settings.Volume, multiplier, suffix);

            slider.onValueChanged.AddListener(v =>
            {
                UpdateValueReadout(valueText, v, multiplier, suffix);
                player.SetVolume(v);
            });

            player.OnVolumeChanged += v =>
            {
                if (slider != null)
                {
                    slider.SetValueWithoutNotify(v);
                }
                UpdateValueReadout(valueText, v, multiplier, suffix);
            };

            bool hasLayoutGroup = lca.GetComponent<UnityEngine.UI.LayoutGroup>() != null ||
                                  lca.GetComponent<SFS.UI.LayoutGroup>() != null;
            if (!hasLayoutGroup && musicRow is RectTransform musicRect && soundRow is RectTransform soundRect &&
                clone.transform is RectTransform cloneRect)
            {
                Vector2 step = musicRect.anchoredPosition - soundRect.anchoredPosition;
                if (step == Vector2.zero)
                {
                    step = new Vector2(0f, -(musicRect.rect.height + 10f));
                }
                cloneRect.anchoredPosition = musicRect.anchoredPosition + step;
            }

            FluorineRowLayoutRefresher refresher = clone.AddComponent<FluorineRowLayoutRefresher>();
            refresher.Initialize(lca as RectTransform);
            refresher.RefreshLayout();

            Debug.Log($"[Fluorine] Injected '{RowName}' slider under '{lca.name}' at sibling index {clone.transform.GetSiblingIndex()}.");
        }

        private static void UpdateLabelTexts(GameObject row, TMP_Text valueText, float volume, float multiplier, string suffix)
        {
            TMP_Text[] tmpTexts = row.GetComponentsInChildren<TMP_Text>(true);
            if (tmpTexts.Length > 0)
            {
                foreach (TMP_Text tmp in tmpTexts)
                {
                    if (tmp != valueText)
                    {
                        tmp.text = RowLabel;
                    }
                }
            }
            else
            {
                foreach (Text legacyText in row.GetComponentsInChildren<Text>(true))
                {
                    legacyText.text = RowLabel;
                }
            }

            UpdateValueReadout(valueText, volume, multiplier, suffix);
        }

        private static void UpdateValueReadout(TMP_Text valueText, float volume, float multiplier, string suffix)
        {
            if (valueText != null)
            {
                valueText.text = $"{Math.Round(volume * multiplier)}{suffix}";
            }
        }

        private static Transform FindLowestCommonAncestor(Transform a, Transform b)
        {
            HashSet<Transform> ancestorsA = new HashSet<Transform>();
            for (Transform cur = a; cur != null; cur = cur.parent)
            {
                ancestorsA.Add(cur);
            }

            for (Transform cur = b; cur != null; cur = cur.parent)
            {
                if (ancestorsA.Contains(cur))
                {
                    return cur;
                }
            }

            return null;
        }

        private static Transform GetDirectChildContaining(Transform parent, Transform descendant)
        {
            Transform cur = descendant;
            while (cur != null && cur.parent != parent)
            {
                cur = cur.parent;
            }
            return cur;
        }

        private sealed class FluorineRowLayoutRefresher : MonoBehaviour
        {
            private RectTransform _container;

            public void Initialize(RectTransform container)
            {
                _container = container;
            }

            private void OnEnable()
            {
                RefreshLayout();
            }

            public void RefreshLayout()
            {
                if (_container == null)
                {
                    return;
                }

                LayoutRebuilder.ForceRebuildLayoutImmediate(_container);
                NewElement[] elements = _container.GetComponentsInParent<NewElement>(true);
                foreach (NewElement element in elements)
                {
                    element.UpdateHierarchy();
                }
            }
        }
    }
}
