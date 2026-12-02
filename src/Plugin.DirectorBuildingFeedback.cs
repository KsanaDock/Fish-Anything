using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GullSync
{
    public sealed partial class Plugin
    {
        private const int ImpactsPerMessage = 5, MaxPendingImpacts = 20;
        private const float ImpactRange = 80f;
        private readonly List<(Collider Target, DirectorBuildingImpact Impact)> buildingImpacts =
            new List<(Collider, DirectorBuildingImpact)>(MaxPendingImpacts);
        private readonly DirectorBuildingEffects buildingEffects = new DirectorBuildingEffects();
        private readonly DirectorBuildingAudio buildingAudio = new DirectorBuildingAudio();

        private void QueueBuildingImpact(Collider collider, DirectorBuildingImpact impact)
        {
            // Several pellets can hit the same part in one update. A break takes priority over chips.
            int firstHit = -1;
            for (int i = 0; i < buildingImpacts.Count; ++i)
            {
                var pending = buildingImpacts[i];
                if (ReferenceEquals(pending.Target, collider))
                {
                    if (impact.Broken) buildingImpacts[i] = (collider, impact);
                    return;
                }
                if (!pending.Impact.Broken && firstHit < 0) firstHit = i;
            }
            if (buildingImpacts.Count < MaxPendingImpacts) buildingImpacts.Add((collider, impact));
            else if (impact.Broken && firstHit >= 0) buildingImpacts[firstHit] = (collider, impact);
        }

        private void FlushBuildingImpacts(byte island)
        {
            if (buildingImpacts.Count == 0) return;
            try
            {
                foreach (var pending in buildingImpacts) PlayBuildingImpact(pending.Impact);
                if (directorLink?.Ready != true || sceneSubscribers.Count == 0) return;
                for (int start = 0; start < buildingImpacts.Count; start += ImpactsPerMessage)
                {
                    var effects = new JArray();
                    bool hasBreak = false;
                    int end = System.Math.Min(start + ImpactsPerMessage, buildingImpacts.Count);
                    for (int i = start; i < end; ++i)
                    {
                        effects.Add(buildingImpacts[i].Impact.Pack());
                        hasBreak |= buildingImpacts[i].Impact.Broken;
                    }
                    foreach (var subscriber in sceneSubscribers)
                    {
                        var message = new JObject
                        {
                            ["kind"] = "world_impacts", ["island"] = island,
                            ["subscription"] = subscriber.Value, ["effects"] = effects.DeepClone()
                        };
                        directorLink.Send(subscriber.Key, message, reliable: hasBreak);
                    }
                }
            }
            finally { buildingImpacts.Clear(); }
        }

        private void ReceiveBuildingImpacts(JObject message)
        {
            if (!sceneSubscribed || peerSceneRevision < 0 || IslandManager.IsLoading ||
                !ReadSceneInteger(message, "island", out int island) || island != OnlineIslandManager.CurIsland ||
                sceneIsland != island || ReadSceneSubscription(message) != sceneSubscription ||
                message["effects"] is not JArray effects || effects.Count > ImpactsPerMessage) return;
            foreach (var effect in effects)
                if (DirectorBuildingImpact.TryRead(effect, out var impact)) PlayBuildingImpact(impact);
        }

        private void PlayBuildingImpact(DirectorBuildingImpact impact)
        {
            var camera = directorPlayer ? directorPlayer.CamObject : null;
            if (!camera || (camera.position - impact.Point).sqrMagnitude > ImpactRange * ImpactRange) return;
            // Presentation failures must not interrupt damage or the scene messages.
            try { buildingEffects.Play(impact.Point, impact.Normal, impact.Center, impact.Size, impact.Yaw, impact.Tint, impact.Broken); }
            catch (System.Exception error) { ReportDirectorError(error); }
            try { buildingAudio.Play(impact.Point, impact.Broken); }
            catch (System.Exception error) { ReportDirectorError(error); }
        }

        private void ClearBuildingFeedback()
        {
            buildingImpacts.Clear();
            buildingEffects.Clear();
            buildingAudio.Clear();
        }
    }
}
