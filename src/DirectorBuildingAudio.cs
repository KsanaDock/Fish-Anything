using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Audio;
using Object = UnityEngine.Object;

namespace GullSync
{
    internal sealed class DirectorBuildingAudio : IDisposable
    {
        private const int SampleRate = 24000;
        private const int ImpactVoices = 5;
        private const int ShatterVoices = 3;
        private const int Variations = 3;
        private static readonly FieldInfo Manager = AccessTools.Field(typeof(AudioManager), "_instance");
        private static readonly FieldInfo EffectsGroup = AccessTools.Field(typeof(AudioManager), "_fxGroup");
        private readonly AudioClip[] hits = new AudioClip[Variations];
        private readonly AudioClip[] breaks = new AudioClip[Variations];
        private readonly Voice[] voices = new Voice[ImpactVoices + ShatterVoices];
        private GameObject root;
        private int nextHit, nextBreak;
        private bool disposed;

        private struct Voice
        {
            internal AudioSource Source;
            internal float Started;
        }

        internal void Play(Vector3 position, bool broken)
        {
            if (disposed) return;
            float distance = broken ? 64f : 45f;
            var player = Player.LocalPlayer;
            var camera = player && player.Camera ? player.Camera.Cam : null;
            if (camera && (position - camera.transform.position).sqrMagnitude >= distance * distance) return;

            int first = broken ? ImpactVoices : 0;
            int end = broken ? voices.Length : ImpactVoices;
            float now = Time.unscaledTime;
            int available = -1;
            for (int i = first; i < end; i++)
            {
                var voice = voices[i];
                if (!voice.Source || !voice.Source.isPlaying)
                {
                    if (available < 0) available = i;
                    continue;
                }
                // A burst of overlapping pellets shouldn't stack the same sound at one spot.
                if (now - voice.Started < (broken ? .085f : .052f) &&
                    (voice.Source.transform.position - position).sqrMagnitude < (broken ? .49f : .16f)) return;
            }
            if (available < 0) return;

            ref var target = ref voices[available];
            if (!target.Source) target.Source = CreateVoice();
            var emitter = target.Source;
            emitter.transform.position = position;
            emitter.minDistance = broken ? 8f : 5f;
            emitter.maxDistance = distance;
            emitter.priority = broken ? 48 : 76;
            emitter.volume = broken ? .92f : .72f;
            emitter.outputAudioMixerGroup = NativeEffectsGroup();
            var clips = broken ? breaks : hits;
            int variation = broken ? nextBreak : nextHit;
            if (broken) nextBreak = (nextBreak + 1) % Variations;
            else nextHit = (nextHit + 1) % Variations;
            if (!clips[variation]) clips[variation] = Synthesize(broken, variation);
            emitter.clip = clips[variation];
            target.Started = now;
            emitter.Play();
        }

        private AudioSource CreateVoice()
        {
            if (!root)
            {
                root = new GameObject("GullSync building audio");
                Object.DontDestroyOnLoad(root);
            }
            var child = new GameObject("Spatial emitter");
            child.transform.SetParent(root.transform, false);
            var source = child.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.spatialBlend = 1f;
            source.dopplerLevel = 0f;
            source.rolloffMode = AudioRolloffMode.Linear;
            return source;
        }

        private static AudioMixerGroup NativeEffectsGroup()
        {
            var manager = Manager?.GetValue(null) as AudioManager;
            return manager ? EffectsGroup?.GetValue(manager) as AudioMixerGroup : null;
        }

        private static AudioClip Synthesize(bool broken, int variation)
        {
            var random = new System.Random(51071 + variation * 139 + (broken ? 7919 : 0));
            var samples = new float[SampleRate * (broken ? 440 : 132) / 1000];
            float pitch = 1f + (variation - 1) * .075f;
            if (broken)
            {
                // Put the main crack and rubble after the native gun and material impact transient.
                Burst(samples, random, 48, 76, .31f, 420f * pitch, .48f, 45f);
                Burst(samples, random, 88, 87, 1.00f, 940f * pitch, .34f, 44f);
                Burst(samples, random, 91, 60, .73f, 2230f * pitch, .31f, 58f);
                Burst(samples, random, 140 + variation * 5, 80, .82f, 1460f * pitch, .32f, 55f);
                Burst(samples, random, 182 - variation * 4, 78, .66f, 870f * pitch, .47f, 48f);
                Burst(samples, random, 226 + variation * 4, 73, .59f, 1720f * pitch, .29f, 52f);
                Burst(samples, random, 265 - variation * 5, 78, .41f, 730f * pitch, .40f, 45f);
                Burst(samples, random, 307 + variation * 4, 65, .32f, 1370f * pitch, .30f, 54f);
                Burst(samples, random, 352 - variation * 6, 75, .21f, 560f * pitch, .38f, 44f);
            }
            else
            {
                Burst(samples, random, 39, 68, .93f, 820f * pitch, .64f, 59f);
                Burst(samples, random, 41, 44, .54f, 2310f * pitch, .27f, 77f);
                Burst(samples, random, 74 + variation * 3, 44, .23f, 1380f * pitch, .40f, 65f);
            }

            float peak = .01f;
            for (int i = 0; i < samples.Length; i++) peak = Math.Max(peak, Math.Abs(samples[i]));
            for (int i = 0; i < samples.Length; i++)
            {
                float value = samples[i] / peak;
                // Lift the quieter debris against gunfire, with a bounded soft peak.
                samples[i] = (broken ? .92f : .84f) * value * 1.5f / (1f + .5f * Math.Abs(value));
            }
            var clip = AudioClip.Create(broken ? "GullSync structure shatter" : "GullSync structure hit",
                samples.Length, 1, SampleRate, false);
            if (!clip) throw new InvalidOperationException("Could not create a building sound clip.");
            if (!clip.SetData(samples, 0))
            {
                Object.Destroy(clip);
                throw new InvalidOperationException("Could not load building sound samples.");
            }
            return clip;
        }

        private static void Burst(float[] samples, System.Random random, int startMs, int lengthMs, float gain,
            float frequency, float resonance, float decay)
        {
            int offset = SampleRate * startMs / 1000;
            int count = Math.Min(SampleRate * lengthMs / 1000, samples.Length - offset);
            float lowNoise = 0f, phase = 0f;
            for (int i = 0; i < count; i++)
            {
                float t = (float)i / SampleRate;
                float noise = (float)random.NextDouble() * 2f - 1f;
                lowNoise += .24f * (noise - lowNoise);
                phase += 2f * Mathf.PI * frequency * (.62f + .38f * Mathf.Exp(-t * 44f)) / SampleRate;
                float tone = Mathf.Sin(phase) + .19f * Mathf.Sin(phase * 2.41f);
                float envelope = Mathf.Min(1f, t * 1900f) * Mathf.Exp(-decay * t) * Mathf.Min(1f, (count - i - 1) / 80f);
                samples[offset + i] += gain * envelope * (resonance * tone + (1f - resonance) * (noise - .56f * lowNoise));
            }
        }

        internal void Clear()
        {
            foreach (var voice in voices)
                if (voice.Source) voice.Source.Stop();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Clear();
            if (root) Object.Destroy(root);
            foreach (var clip in hits)
                if (clip) Object.Destroy(clip);
            foreach (var clip in breaks)
                if (clip) Object.Destroy(clip);
        }
    }
}
