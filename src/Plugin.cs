using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using Steamworks;
using UnityEngine;

namespace GullSync
{
    [BepInPlugin("com.ksanadock.howtofish.gullsync", "GullSync", "0.12.17")]
    public sealed partial class Plugin : BaseUnityPlugin
    {
        private const string LobbyKey = "ksana_gull_v1";
        private const string HeadLobbyKey = "ksana_player_head_v1";
        private const string SteamHeadKey = "ksana_player_head_steam_v1";
        private const string HeadLabelKey = "ksana_player_head_label_v1";
        private const string HeadCreditKey = "ksana_player_head_credit_v1";
        private const string Original = "original";
        private HeadCatalog catalog;
        private ConfigEntry<string> skinSetting;
        private string skin;
        private string SkinName => catalog.Label(directorHead ?? skin);
        private Font panelFont;
        private GUISkin panelSkin;
        private readonly PeerLink link = new PeerLink();
        private SteamAvatarLink steam;
        private readonly Dictionary<string, Mesh> models = new Dictionary<string, Mesh>();
        private readonly List<CSteamID> peers = new List<CSteamID>();
        private readonly Dictionary<ulong, string> offers = new Dictionary<ulong, string>();
        private readonly Dictionary<ulong, string> steamOffers = new Dictionary<ulong, string>();
        private readonly Dictionary<ulong, string> versions = new Dictionary<ulong, string>();
        private readonly Dictionary<ulong, (string Hash, int Count, float RetryAt)> autoAttempts =
            new Dictionary<ulong, (string, int, float)>();
        private IPAddress[] interfaces = Array.Empty<IPAddress>();
        private int selected;
        private ulong lobby, local, pulling;
        private float nextCheck;
        private DateTime expires;
        private byte[] sharedBytes;
        private string sharedHash;
        private string sharedLabel;
        private string selectedCredit, sharedCredit;
        private bool showCredit;
        private string invitation, status = "单人可直接预览，和朋友同房时可以同步头套。";
        private bool open;
        private Vector2 scroll;
        private CursorLockMode oldLock;
        private bool oldCursor;
        private CancellationTokenSource cancellation;
        private Task<byte[]> request;
        private string requestedOffer, requestedHash;
        private bool pullingSteam;
        private Material feathers;
        private Texture2D palette;
        private Mesh previewMesh;
        private string previewVersion;
        private string notice;
        private float noticeUntil;
        private CatchQueue catchQueue;
        private CatchCommand catchCommand;
        private float nextCommandSpawn;
        private float nextCatchPoll, nextItemCatalog;

        private void Awake()
        {
            I18n.Bind(Config);
            HeadVisual.Install();
            steam = new SteamAvatarLink(GetSteamShare, HasSteamShare);
            catalog = new HeadCatalog(Path.GetDirectoryName(Info.Location),
                Path.Combine(Paths.ConfigPath, "GullSync", "received-heads"));
            skinSetting = Config.Bind("Appearance", "Head", "nai-wa", "Last selected local head.");
            skin = catalog.Resolve(skinSetting.Value) ?? catalog.DefaultId;
            selectedCredit = catalog.ReadCredit(skin);
            try
            {
                catchQueue = new CatchQueue(GetCatchMaterial, Notify);
                FishingCatchHook.Install(catchQueue, PublishCatchAppearance);
            }
            catch (Exception error)
            {
                FishingCatchHook.Uninstall();
                catchQueue?.Dispose();
                catchQueue = null;
                Logger.LogError("FishDesk initialization failed: " + error);
            }
            if (catchQueue != null)
            {
                try
                {
                    catchCommand = new CatchCommand(Path.Combine(Path.GetDirectoryName(Info.Location), "catch-library"),
                        SpawnCommand, Notify, GenerateDirectorAsset, direct: SubmitDirector, drawDirectorSettings: DrawDirectorSettings,
                        buildWorld: directorWorld, canSelectBuild: CanSelectDirectorBuild,
                        readBuildings: directorBuildingArchive.ReadAll, placeBuilding: PlaceArchivedDirectorBuilding,
                        canGuestCreate: () => GuestCanCreate, drawNativePropOptions: DrawLibraryEquipment,
                        spawnNativeProp: ApplyLibraryEquipment);
                    InitializeDirector();
                }
                catch (Exception error) { Logger.LogError("Catch command initialization failed: " + error); }
            }
            Logger.LogInfo($"Fish Anything (GullSync) ready with {catalog.Ids.Count - 1} selectable heads. F6: third person, F7: next head, F8: character picker, F10: prop panel, F11: director and quick create.");
            Notify(I18n.T(
                "F6 第三人称    ·    F7 切换头套    ·    F8 选择形象    ·    F11 导演轮盘",
                "F6 Third Person    ·    F7 Next Head    ·    F8 Heads    ·    F11 Wheel"));
        }

        private void Update()
        {
            if (catchQueue != null && Time.unscaledTime >= nextCatchPoll)
            {
                nextCatchPoll = Time.unscaledTime + 0.6f;
                try
                {
                    catchQueue.Poll();
                    if (Time.unscaledTime >= nextItemCatalog)
                    {
                        nextItemCatalog = Time.unscaledTime + 4f;
                        var items = FishingCatchHook.GetCatalog();
                        if (items.Count > 0) { catchQueue.PublishCatalog(items); nextItemCatalog += 26f; }
                    }
                }
                catch (Exception error)
                {
                    nextCatchPoll += 4f;
                    Logger.LogWarning("FishDesk: " + error.GetBaseException().Message);
                }
            }
            bool commandWasOpen = catchCommand?.IsOpen == true;
            catchCommand?.Update(!open && Player.LocalPlayer &&
                (commandWasOpen || !Player.LocalPlayer.BlockInputs));
            if (!commandWasOpen && catchCommand?.IsOpen != true)
            {
                if (Input.GetKeyDown(KeyCode.F8)) SetOpen(!open);
                if (Input.GetKeyDown(KeyCode.F6)) Run(TogglePreview);
                if (Input.GetKeyDown(KeyCode.F7)) Run(SelectNextSkin);
            }
            bool poll = Time.unscaledTime >= nextCheck;
            if (poll)
            {
                nextCheck = Time.unscaledTime + 0.35f;
                try { CheckLobby(); }
                catch (Exception error) { status = error.GetBaseException().Message; }
                GameAvatar.Refresh(models, feathers);
            }
            try { steam.Tick(lobby, local); }
            catch (InvalidOperationException) when (SteamManager.CurrentLobbyID.m_SteamID == 0) { }
            TickCatchRoom(poll);
            TickDirector();
            if (request != null && request.IsCompleted) CompletePull();
            CompleteAssetDownload();
            if (poll)
            {
                SyncAssetLists();
                SyncPublishedHeads();
            }
        }

        private Material GetCatchMaterial()
        {
            if (!feathers) feathers = GullModel.CreateMaterial(out palette);
            return feathers;
        }

        private string SpawnCommand(CatchLibrary.Entry entry, byte[] model, float sizeMeters, CatchBehavior behavior, CatchDelivery delivery)
        {
            bool isHost = CatchSpawn.IsHost;
            if (!isHost && !GuestCanCreate) return "请让房主在 F8 开启好友共创。";
            if (isHost && delivery != CatchDelivery.NextCatch && Time.unscaledTime < nextCommandSpawn)
                return "请稍等一下再生成下一个道具。";
            try
            {
                byte[] bytes = model ?? entry.ReadModel();
                if (!isHost) return SubmitGuestProp(entry.Name, bytes, sizeMeters, behavior, delivery);
                SpawnRoomProp(Player.LocalPlayer, entry.Name, bytes, sizeMeters, behavior, delivery);
                return null;
            }
            catch (Exception error)
            {
                Logger.LogWarning("GullSync command: " + error.GetBaseException().Message);
                return error.GetBaseException().Message;
            }
        }

        private void CheckLobby()
        {
            ulong current = SteamManager.CurrentLobbyID.m_SteamID;
            ulong owner;
            if (!ulong.TryParse(GameAvatar.LocalPlayerId(), out owner)) owner = 0;
            if (current != lobby || owner != local)
            {
                ResetSession();
                lobby = current;
                local = owner;
                if (lobby != 0 && local != 0)
                    SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), EquippedKey, Original);
            }
            if (lobby == 0 || local == 0) return;
            if (invitation != null && DateTime.UtcNow >= expires)
            {
                // Rotate the temporary invitation while its owner is still in this lobby.
                OpenLanShare(sharedBytes);
                Announce(sharedHash);
            }
            var room = new CSteamID(lobby);
            int count = SteamMatchmaking.GetNumLobbyMembers(room);
            peers.Clear();
            offers.Clear();
            steamOffers.Clear();
            for (int i = 0; i < count; i++)
            {
                var id = SteamMatchmaking.GetLobbyMemberByIndex(room, i);
                if (!id.IsValid() || id.m_SteamID == local) continue;
                peers.Add(id);
                string offer = GetOffer(room, id);
                if (!string.IsNullOrEmpty(offer)) offers[id.m_SteamID] = offer;
                string steamHash = SteamMatchmaking.GetLobbyMemberData(room, id, SteamHeadKey);
                if (SteamAvatarLink.IsHash(steamHash)) steamOffers[id.m_SteamID] = steamHash;
            }
            ReadAssetOffers(room);
            if (request != null && (!(pullingSteam ? steamOffers : offers).TryGetValue(pulling, out string currentOffer) ||
                currentOffer != requestedOffer)) cancellation.Cancel();
            foreach (ulong member in new List<ulong>(autoAttempts.Keys))
                if (!steamOffers.ContainsKey(member) || peerEquipped.ContainsKey(member)) autoAttempts.Remove(member);
            UpdateRemoteWear();
            foreach (ulong member in new List<ulong>(versions.Keys))
            {
                if (member == local || peerEquipped.ContainsKey(member) || offers.ContainsKey(member) || steamOffers.ContainsKey(member)) continue;
                Forget(member);
            }
        }

        private void SyncPublishedHeads()
        {
            if (request != null || assetDownload != null || local == 0 || lobby == 0) return;
            float now = Time.unscaledTime;
            foreach (var peer in peers)
            {
                ulong member = peer.m_SteamID;
                if (peerEquipped.ContainsKey(member) || !steamOffers.TryGetValue(member, out string hash) ||
                    (versions.TryGetValue(member, out string installed) && installed == hash)) continue;
                var previous = autoAttempts.TryGetValue(member, out var old) && old.Hash == hash ? old : default;
                if (previous.Count >= 2 || now < previous.RetryAt) continue;
                autoAttempts[member] = (hash, previous.Count + 1, now + 7f);
                Run(() => Pull(member, true));
                if (request != null) return;
            }
        }

        private static string GetOffer(CSteamID room, CSteamID member)
        {
            string head = SteamMatchmaking.GetLobbyMemberData(room, member, HeadLobbyKey);
            return string.IsNullOrEmpty(head) ? SteamMatchmaking.GetLobbyMemberData(room, member, LobbyKey) : head;
        }

        private string ApplyModel(ulong id, byte[] bytes, string version, bool collect = false, string label = null, string credit = null)
        {
            if (versions.TryGetValue(id, out var previous) && previous == version) return null;
            if (!feathers) feathers = GullModel.CreateMaterial(out palette);
            var decoded = GullModel.Decode(bytes);
            string collected = null;
            try
            {
                if (collect && AvatarPackage.IsHead(decoded))
                {
                    collected = catalog.StoreReceived(bytes, version, label);
                    catalog.SavePeerCredit(collected, credit);
                }
            }
            catch { Destroy(decoded); throw; }
            string key = id.ToString(CultureInfo.InvariantCulture);
            models.TryGetValue(key, out var old);
            models[key] = decoded;
            versions[id] = version;
            if (old) Destroy(old);
            return collected;
        }

        private void Forget(ulong id)
        {
            string key = id.ToString(CultureInfo.InvariantCulture);
            if (models.TryGetValue(key, out var old)) { models.Remove(key); if (old) Destroy(old); }
            versions.Remove(id);
        }

        private void SelectNextSkin()
        {
            var ids = catalog.Ids;
            int current = 0;
            while (current < ids.Count && ids[current] != (directorHead ?? skin)) current++;
            SelectSkin(ids[(current + 1) % ids.Count]);
        }

        private void SelectSkin(string nextSkin)
        {
            PreparePreview(nextSkin);
            ForgetDirectorHead();
            skin = nextSkin;
            selectedCredit = catalog.ReadCredit(skin);
            showCredit = false;
            skinSetting.Value = skin;
            ThirdPersonPreview.SetEnabled(true);
            if (local != 0 && lobby != 0 && lobby == SteamManager.CurrentLobbyID.m_SteamID)
                EquipInRoom();
            GameAvatar.Refresh(models, feathers);
            Notify(I18n.T("当前形象：", "Head: ") + SkinName);
            Logger.LogInfo("Selected head: " + skin);
        }

        private void PreparePreview(string id)
        {
            if (id == Original)
            {
                GameAvatar.SetLocalPreview(null);
                GameAvatar.SetNativePreview(true);
                return;
            }
            var bytes = catalog.Load(id);
            LoadPreview(bytes, HeadPacket.Hash(bytes));
            GameAvatar.SetNativePreview(false);
        }

        private void LoadPreview(byte[] bytes, string version)
        {
            if (!feathers) feathers = GullModel.CreateMaterial(out palette);
            if (!previewMesh || version != previewVersion)
            {
                Mesh next = GullModel.Decode(bytes);
                if (previewMesh) Destroy(previewMesh);
                previewMesh = next;
                previewVersion = version;
            }
            GameAvatar.SetLocalPreview(previewMesh);
        }

        private void TogglePreview()
        {
            bool enable = !ThirdPersonPreview.Enabled;
            if (enable) PreparePreview(directorHead ?? skin);
            else
            {
                GameAvatar.SetLocalPreview(null);
                GameAvatar.SetNativePreview(false);
            }
            ThirdPersonPreview.SetEnabled(enable);
            GameAvatar.Refresh(models, feathers);
            string message = !enable ? I18n.T("已返回第一人称", "First Person View")
                : Player.LocalPlayer ? I18n.T("第三人称 · " + SkinName + "    F7 换头    F6 返回", "Third Person · " + SkinName + "    F7 Next    F6 Back")
                : I18n.T("已选择" + SkinName + "，进入游戏后显示", "Selected " + SkinName + " (visible in-game)");
            Notify(message);
            Logger.LogInfo(message);
        }

        private void Notify(string message)
        {
            directorNoticeVersion++;
            status = notice = message;
            noticeUntil = Time.unscaledTime + 5f;
        }

        private void UpdateLegacyOffer()
        {
            if (!publishedAssets.TryGetValue(equippedHash, out var entry))
            {
                StopLegacyOffer();
                return;
            }
            if (sharedBytes != null && sharedHash == equippedHash) return;
            if (interfaces.Length == 0) RefreshInterfaces();
            var bytes = catalog.LoadMatching(equippedHash);
            if (bytes == null) { StopLegacyOffer(); return; }
            try
            {
                sharedLabel = entry.Label;
                sharedCredit = entry.Credit;
                sharedBytes = bytes;
                sharedHash = equippedHash;
                if (invitation == null || DateTime.UtcNow >= expires) OpenLanShare(bytes);
                else
                {
                    try { link.UpdateModel(bytes); }
                    catch (InvalidOperationException) { OpenLanShare(bytes); }
                }
                Announce(sharedHash);
            }
            catch { StopLegacyOffer(); throw; }
        }

        private void OpenLanShare(byte[] bytes)
        {
            invitation = null;
            link.Stop();
            if (interfaces.Length == 0) return;
            try
            {
                invitation = link.Share(interfaces[selected], local, lobby, bytes);
                expires = DateTime.UtcNow.AddMinutes(PeerLink.OfferMinutes - 1);
            }
            catch (SocketException error) { Logger.LogWarning("LAN appearance share: " + error.Message); }
        }

        private void Announce(string hash)
        {
            var room = new CSteamID(lobby);
            SteamMatchmaking.SetLobbyMemberData(room, HeadLabelKey, hash + "|" + sharedLabel);
            SteamMatchmaking.SetLobbyMemberData(room, HeadCreditKey, sharedCredit == null ? "" : hash + "|" + sharedCredit);
            SteamMatchmaking.SetLobbyMemberData(room, HeadLobbyKey, invitation == null ? "" : invitation + "|" + hash);
            SteamMatchmaking.SetLobbyMemberData(room, SteamHeadKey, hash);
        }

        private static string ReadSharedText(CSteamID room, CSteamID member, string hash, string field)
        {
            string value = SteamMatchmaking.GetLobbyMemberData(room, member, field);
            string prefix = hash + "|";
            return value != null && value.StartsWith(prefix, StringComparison.Ordinal)
                ? value.Substring(prefix.Length) : null;
        }

        private void StopLegacyOffer()
        {
            try
            {
                if (sharedBytes != null && lobby != 0 && SteamManager.CurrentLobbyID.m_SteamID == lobby)
                {
                    SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), HeadLobbyKey, "");
                    SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), SteamHeadKey, "");
                    SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), HeadLabelKey, "");
                    SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobby), HeadCreditKey, "");
                }
            }
            catch (InvalidOperationException error) { Logger.LogDebug(error.Message); }
            finally
            {
                invitation = null;
                sharedBytes = null;
                sharedHash = null;
                sharedLabel = null;
                sharedCredit = null;
                link.Stop();
            }
        }

        private void Pull(ulong member, bool viaSteam)
        {
            if (request != null || assetDownload != null ||
                !(viaSteam ? steamOffers : offers).TryGetValue(member, out var offer)) return;
            string lanInvite = null, hash = offer;
            if (!viaSteam)
            {
                var parts = offer.Split('|');
                if (parts.Length != 2 || !SteamAvatarLink.IsHash(parts[1]) || PeerLink.InviteOwner(parts[0]) != member)
                    throw new InvalidDataException("头像分享信息无效。");
                lanInvite = parts[0];
                hash = parts[1];
            }
            if (versions.TryGetValue(member, out var installed) && installed == hash)
            {
                status = "已是该玩家的最新外观。";
                return;
            }
            var cached = catalog.LoadMatching(hash);
            if (cached != null)
            {
                ShowPeerHead(new CSteamID(member), cached, hash);
                return;
            }
            pulling = member;
            pullingSteam = viaSteam;
            requestedOffer = offer;
            requestedHash = hash;
            cancellation = new CancellationTokenSource();
            try
            {
                request = viaSteam ? steam.PullAsync(lobby, member, hash, cancellation.Token)
                    : PeerLink.PullAsync(lanInvite, lobby, member, cancellation.Token);
            }
            catch { cancellation.Dispose(); cancellation = null; throw; }
            status = viaSteam ? "正在通过 Steam 下载头像……" : "正在通过局域网直连下载……";
        }

        private void CompletePull()
        {
            try
            {
                var bytes = request.GetAwaiter().GetResult();
                var id = new CSteamID(pulling);
                var room = new CSteamID(lobby);
                string currentOffer = pullingSteam ? SteamMatchmaking.GetLobbyMemberData(room, id, SteamHeadKey)
                    : GetOffer(room, id);
                if (SteamManager.CurrentLobbyID.m_SteamID != lobby || !SteamManager.IsCurrentLobbyMember(id) ||
                    currentOffer != requestedOffer)
                    throw new InvalidOperationException("房间或分享内容已变更，请再点一次同步。");
                string hash = HeadPacket.Hash(bytes);
                if (requestedHash != hash)
                    throw new InvalidDataException("对方刚更新了外观，请再点一次同步。");
                ShowPeerHead(id, bytes, hash);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                var cause = error.GetBaseException();
                status = !pullingSteam && (cause is TimeoutException || cause is SocketException)
                    ? "无法直连分享者。请核对双方的局域网地址和游戏的防火墙权限，再点同步。"
                    : "同步失败：" + cause.Message;
                Logger.LogWarning("Appearance sync failed: " + cause.Message);
            }
            finally { request = null; cancellation.Dispose(); cancellation = null; }
        }

        private void ShowPeerHead(CSteamID member, byte[] bytes, string hash)
        {
            var room = new CSteamID(lobby);
            string acquired = ApplyModel(member.m_SteamID, bytes, hash, true,
                ReadSharedText(room, member, hash, HeadLabelKey), ReadSharedText(room, member, hash, HeadCreditKey));
            GameAvatar.Refresh(models, feathers);
            status = acquired == null ? "同房好友的外观已同步。"
                : "已同步「" + catalog.Label(acquired) + "」，可在上方选用。";
            Logger.LogInfo(status);
        }

        private void ResetSession()
        {
            StopLegacyOffer();
            ResetCatchRoom();
            ResetAssetRoom();
            if (cancellation != null)
            {
                cancellation.Cancel();
                request?.ContinueWith(t => { var ignored = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                cancellation.Dispose();
                request = null;
                cancellation = null;
            }
            GameAvatar.Clear();
            foreach (var mesh in models.Values) if (mesh) Destroy(mesh);
            models.Clear(); versions.Clear(); peers.Clear(); offers.Clear(); steamOffers.Clear(); autoAttempts.Clear();
        }

        private void SetOpen(bool visible)
        {
            open = visible;
            if (visible)
            {
                oldLock = Cursor.lockState; oldCursor = Cursor.visible;
                if (invitation == null) RefreshInterfaces();
            }
            else { Cursor.lockState = oldLock; Cursor.visible = oldCursor; }
        }

        private void RefreshInterfaces()
        {
            IPAddress previous = interfaces.Length > 0 ? interfaces[selected] : null;
            interfaces = Array.FindAll(PeerLink.LocalAddresses(), ip => !IPAddress.IsLoopback(ip));
            selected = Math.Max(0, Array.IndexOf(interfaces, previous));
        }

        private void LateUpdate()
        {
            if (open) { Cursor.lockState = CursorLockMode.None; Cursor.visible = true; }
            else catchCommand?.HoldCursor();
            RefreshDirectorSelectionOutline();
            buildingEffects.Tick();
        }

        private void OnGUI()
        {
            if (!open && catchCommand?.DrawsOverlay != true && Time.unscaledTime >= noticeUntil) return;
            var previousSkin = GUI.skin;
            if (!panelSkin)
            {
                panelSkin = Instantiate(previousSkin);
                panelFont = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "Microsoft JhengHei", "SimHei", "Arial" }, 17);
                if (panelFont) panelSkin.font = panelFont;
            }
            GUI.skin = panelSkin;
            try
            {
                if (catchCommand?.DrawsOverlay == true) catchCommand.Draw();
                else DrawPanel();
            }
            finally { GUI.skin = previousSkin; }
        }

        private GUIStyle noticeStyle;

        private void DrawPanel()
        {
            if (!open)
            {
                if (Time.unscaledTime < noticeUntil)
                {
                    float bannerWidth = Mathf.Min(460, Screen.width - 24);
                    noticeStyle ??= new GUIStyle(GUI.skin.box) { wordWrap = true, alignment = TextAnchor.MiddleCenter };
                    var content = new GUIContent(notice);
                    float bannerHeight = Mathf.Max(34, noticeStyle.CalcHeight(content, bannerWidth));
                    GUI.Box(new Rect((Screen.width - bannerWidth) * 0.5f, 18, bannerWidth, bannerHeight), content, noticeStyle);
                }
                return;
            }
            float width = Mathf.Min(410, Screen.width - 24), height = Mathf.Min(425, Screen.height - 24);
            GUILayout.BeginArea(new Rect(Screen.width - width - 12, (Screen.height - height) * 0.5f, width, height), GUI.skin.box);
            scroll = GUILayout.BeginScrollView(scroll);
            if (assetPicker)
            {
                DrawAssetPicker();
                GUILayout.EndScrollView();
                GUILayout.EndArea();
                return;
            }
            GUILayout.BeginHorizontal();
            GUILayout.Label(I18n.T("选择角色形象 · ", "Head Picker · ") + SkinName);
            if (GUILayout.Button(I18n.IsEnglish ? "中文" : "EN", GUILayout.Width(54)))
                I18n.SetLanguage(I18n.IsEnglish ? "zh" : "en");
            GUILayout.EndHorizontal();
            if (catchQueue != null && GUILayout.Button(I18n.T("下一杆钓获 · 本地模型工作台", "Next Catch · Local 3D Workbench")))
                Run(OpenFishDesk);
            if (InRoom)
            {
                DrawCatchRoomConsent();
                DrawDirectorSceneSync();
                DrawDirectorCreation();
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(I18n.T("分享头套资产", "Share Heads"))) assetPicker = true;
                if (publishedAssets.Count > 0 && GUILayout.Button(I18n.T($"停止分发（{publishedAssets.Count}）", $"Stop Sharing ({publishedAssets.Count})"))) Run(StopDistribution);
                GUILayout.EndHorizontal();
            }
            var choices = catalog.Ids;
            for (int row = 0; row < choices.Count; row += 3)
            {
                GUILayout.BeginHorizontal();
                for (int i = row; i < Math.Min(row + 3, choices.Count); i++)
                {
                    string choice = choices[i];
                    Color previous = GUI.backgroundColor;
                    if (choice == (directorHead ?? skin)) GUI.backgroundColor = new Color(0.65f, 0.9f, 1f);
                    if (GUILayout.Button(catalog.Label(choice), GUILayout.Height(38)))
                        Run(() => { SelectSkin(choice); if (!ThirdPersonPreview.Front) ThirdPersonPreview.SwitchSide(); });
                    GUI.backgroundColor = previous;
                }
                GUILayout.EndHorizontal();
            }
            if (selectedCredit != null)
            {
                if (GUILayout.Button(showCredit ? I18n.T("收起模型署名", "Hide Model Credit") : I18n.T("查看模型署名", "Model Credit"))) showCredit = !showCredit;
                if (showCredit) GUILayout.Label(selectedCredit);
            }
            if (GUILayout.Button(ThirdPersonPreview.Enabled ? I18n.T("返回第一人称（F6）", "First Person (F6)") : I18n.T("第三人称预览（F6）", "Third Person (F6)")))
                Run(TogglePreview);
            if (ThirdPersonPreview.Enabled && GUILayout.Button(ThirdPersonPreview.Front ? I18n.T("从背面看", "Rear View") : I18n.T("从正面看", "Front View")))
                ThirdPersonPreview.SwitchSide();
            if (local == 0 || lobby == 0)
                GUILayout.Label(I18n.T("和朋友进入同一 Steam 房间后即可分享。", "Join the same Steam lobby with friends to sync heads and props."));
            else
            {
                GUILayout.Label(I18n.T("本机局域网地址（分享时同房可见）", "Local LAN address (for room sync)"));
                if (interfaces.Length > 0)
                {
                    string address = interfaces[selected].ToString();
                    if (invitation == null && interfaces.Length > 1 && GUILayout.Button(address + I18n.T("  [切换]", "  [Next]")))
                        selected = (selected + 1) % interfaces.Length;
                    else if (invitation != null || interfaces.Length == 1) GUILayout.Label(address);
                }
                GUILayout.Space(8);
                GUILayout.Label(I18n.T("房间玩家", "Lobby Players"));
                if (peers.Count == 0) GUILayout.Label(I18n.T("等待其他玩家加入", "Waiting for friends to join"));
                foreach (var member in peers)
                {
                    string name = SteamFriends.GetFriendPersonaName(member);
                    if (peerEquipped.ContainsKey(member.m_SteamID) || peerListHashes.ContainsKey(member.m_SteamID))
                    {
                        DrawPeerAssets(member, name);
                        continue;
                    }
                    bool viaSteam = steamOffers.TryGetValue(member.m_SteamID, out string steamHash);
                    bool viaLan = offers.TryGetValue(member.m_SteamID, out string offer);
                    if (!viaSteam && !viaLan) { GUILayout.Label(name + I18n.T("  ·  尚未分享", "  ·  Not sharing")); continue; }
                    bool seen = versions.TryGetValue(member.m_SteamID, out var installed);
                    if (seen && (viaSteam ? steamHash == installed : offer.EndsWith("|" + installed, StringComparison.Ordinal)))
                    {
                        GUILayout.Label(name + I18n.T("  ·  外观已同步", "  ·  Synced"));
                        continue;
                    }
                    if (request != null && pulling == member.m_SteamID)
                    {
                        GUILayout.Label(name + I18n.T("  ·  同步中", "  ·  Syncing"));
                        continue;
                    }
                    GUI.enabled = request == null && assetDownload == null;
                    if (viaSteam && GUILayout.Button(I18n.T("Steam 同步外观 · ", "Sync via Steam · ") + name + (seen ? I18n.T("（有更新）", " (Update)") : "")))
                        Run(() => Pull(member.m_SteamID, true));
                    if (viaLan && (!viaSteam || offer.EndsWith("|" + steamHash, StringComparison.Ordinal)) &&
                        GUILayout.Button(I18n.T("局域网同步外观 · ", "Sync via LAN · ") + name))
                        Run(() => Pull(member.m_SteamID, false));
                    GUI.enabled = true;
                }
            }
            GUILayout.Space(8);
            GUILayout.Label(status);
            if (GUILayout.Button(I18n.T("关闭（F8）", "Close (F8)"))) SetOpen(false);
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private void Run(Action action)
        {
            try { action(); }
            catch (Exception error) { Notify(error.GetBaseException().Message); Logger.LogWarning(status); }
        }

        private void OpenFishDesk()
        {
            string script = Path.Combine(Path.GetDirectoryName(Info.Location), "local-service", "Start-FishDesk.cmd");
            if (!File.Exists(script)) throw new FileNotFoundException("缺少钓获工作台，请重新安装完整的 GullSync 包。");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(script)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(script),
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
            });
        }

        private void OnDestroy()
        {
            DisposeDirector();
            buildingEffects.Dispose();
            buildingAudio.Dispose();
            directorSelectionOutline.Dispose();
            catchCommand?.Dispose();
            FishingCatchHook.Uninstall();
            catchQueue?.Dispose();
            if (open) SetOpen(false);
            ThirdPersonPreview.SetEnabled(false);
            GameAvatar.SetLocalPreview(null);
            GameAvatar.SetNativePreview(false);
            ResetSession();
            CatchConvexMesh.Clear();
            DisposeCatchRoom();
            steam?.Dispose();
            link.Dispose();
            if (previewMesh) Destroy(previewMesh);
            if (feathers) Destroy(feathers);
            if (palette) Destroy(palette);
            if (panelSkin) Destroy(panelSkin);
            if (panelFont) Destroy(panelFont);
            HeadVisual.Uninstall();
        }
    }
}
