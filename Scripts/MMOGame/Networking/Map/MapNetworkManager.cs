using ConcurrentCollections;
using Cysharp.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using LiteNetLibManager;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;
using UnityEngine.Serialization;

namespace MultiplayerARPG.MMO
{
    [DefaultExecutionOrder(DefaultExecutionOrders.MAP_NETWORK_MANAGER)]
    public partial class MapNetworkManager : BaseGameNetworkManager, IAppServer
    {
        public const float TERMINATE_INSTANCE_DELAY = 30f;  // Close instance when no clients connected within 30 seconds
        public const float PARTY_CACHE_EXPIRING = 60 * 6f; // Every 6 mintues, it will reload party data from database to update local cache
        public const float GUILD_CACHE_EXPIRING = 60 * 3f; // Every 3 mintues, it will reload guild data from database to update local cache
        public const float UPDATE_USER_COUNT_DELAY = 5f;  // Update user count every 5 seconds

        public struct PendingSpawnPlayerCharacter
        {
            public long connectionId;
            public string userId;
            public string accessToken;
            public string selectCharacterId;
        }

        /// <summary>
        /// If this is not empty it mean this is temporary instance map
        /// So it won't have to save current map, current position to database
        /// </summary>
        public string MapInstanceId { get; set; }
        public Vector3 MapInstanceWarpToPosition { get; set; }
        public bool MapInstanceWarpOverrideRotation { get; set; }
        public Vector3 MapInstanceWarpToRotation { get; set; }

        [Header("Central Network Connection")]
        public string clusterServerAddress = "127.0.0.1";
        public int clusterServerPort = 6010;
        [FormerlySerializedAs("machineAddress")]
        public string publicAddress = "127.0.0.1";

        [Header("Map Spawn")]
        public int mapSpawnMillisecondsTimeout = 0;

        [Header("Player Disconnection")]
        public int playerCharacterDespawnMillisecondsDelay = 5000;

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        public IDatabaseClient DatabaseClient
        {
            get { return MMOServerInstance.Singleton.DatabaseClient; }
        }
        public IChatProfanityDetector ChatProfanityDetector
        {
            get { return MMOServerInstance.Singleton.ChatProfanityDetector; }
        }
        public ClusterClient ClusterClient { get; private set; }
        public MapNetworkManagerDataUpdater DataUpdater { get; private set; }
#endif

        public bool IsAllocate { get; set; } = false;
        public string ClusterServerAddress { get { return clusterServerAddress; } }
        public int ClusterServerPort { get { return clusterServerPort; } }
        public string AppAddress { get { return publicAddress; } }
        public int AppPort { get { return networkPort; } }
        public string RefId
        {
            get
            {
                if (IsAllocate)
                    return CurrentMapInfo.Id;
                if (IsInstanceMap())
                    return MapInstanceId;
                return CurrentMapInfo.Id;
            }
        }
        public CentralServerPeerType PeerType
        {
            get
            {
                if (IsAllocate)
                    return CentralServerPeerType.AllocateMapServer;
                if (IsInstanceMap())
                    return CentralServerPeerType.InstanceMapServer;
                return CentralServerPeerType.MapServer;
            }
        }
        public bool ProceedingBeforeQuit { get; private set; } = false;
        public bool ReadyToQuit { get; private set; } = false;
        private float _terminatingTime;
        private float _lastUpdateUserCountTime;
        // Listing
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        private readonly ConcurrentDictionary<string, CentralServerPeerInfo> _mapServerConnectionIdsBySceneName = new ConcurrentDictionary<string, CentralServerPeerInfo>();
        private readonly ConcurrentDictionary<string, CentralServerPeerInfo> _instanceMapServerConnectionIdsByInstanceId = new ConcurrentDictionary<string, CentralServerPeerInfo>();
        private readonly ConcurrentDictionary<string, SocialCharacterData> _socialCharactersByUserId = new ConcurrentDictionary<string, SocialCharacterData>();
        private readonly ConcurrentDictionary<string, IPlayerCharacterData> _pendingSpawnPlayerCharactersByUserId = new ConcurrentDictionary<string, IPlayerCharacterData>();
        // Database operations
        private readonly ConcurrentHashSet<StorageId> _loadingStorageIds = new ConcurrentHashSet<StorageId>();
        private readonly ConcurrentHashSet<int> _loadingPartyIds = new ConcurrentHashSet<int>();
        private readonly ConcurrentDictionary<int, float> _loadedPartyTimes = new ConcurrentDictionary<int, float>();
        private readonly ConcurrentHashSet<int> _loadingGuildIds = new ConcurrentHashSet<int>();
        private readonly ConcurrentDictionary<int, float> _loadedGuildTimes = new ConcurrentDictionary<int, float>();
        internal readonly ConcurrentHashSet<StorageId> savingStorageIds = new ConcurrentHashSet<StorageId>();
        internal readonly ConcurrentHashSet<string> savingCharacters = new ConcurrentHashSet<string>();
        internal readonly ConcurrentHashSet<string> savingBuildings = new ConcurrentHashSet<string>();
        internal readonly ConcurrentHashSet<string> cancellingReserveStorageCharacterIds = new ConcurrentHashSet<string>();
        internal readonly ConcurrentDictionary<string, ConcurrentHashSet<StorageId>> storageUsers = new ConcurrentDictionary<string, ConcurrentHashSet<StorageId>>();
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        protected override string ValidateGameDataPatchReload()
        {
            string error = base.ValidateGameDataPatchReload();
            if (!string.IsNullOrEmpty(error))
                return error;
            if (ClusterClient == null || !ClusterClient.IsNetworkActive || !ClusterClient.IsAppRegistered)
                return "Cluster is disconnected; reconnect before broadcasting a patch reload.";
            return string.Empty;
        }

        protected override UniTask BroadcastGameDataPatchReload(string requestId, string databaseId, string releaseId, string payloadHash)
        {
            if (ClusterClient == null || !ClusterClient.IsNetworkActive || !ClusterClient.IsAppRegistered)
                throw new System.InvalidOperationException("Cluster is disconnected; patch reload was not broadcast to other servers.");
            var request = new DataPatchReloadMessage
            {
                requestId = requestId,
                databaseId = databaseId,
                releaseId = releaseId,
                payloadHash = payloadHash,
            };
            ClusterClient.SendPacket(0, DeliveryMethod.ReliableOrdered, MMOMessageTypes.DataPatchReload, writer => writer.PutValue(request));
            return UniTask.CompletedTask;
        }

        private void HandleDataPatchReload(MessageHandlerData handler)
        {
            DataPatchReloadMessage request = handler.ReadMessage<DataPatchReloadMessage>();
            if (request.IsValid)
                QueueGameDataPatchReload(request.requestId, request.databaseId, request.releaseId, request.payloadHash);
        }
#endif

        protected override void Awake()
        {
            PrepareMapHandlers();
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            DataUpdater = gameObject.GetOrAddComponent<MapNetworkManagerDataUpdater>();
            DataUpdater.Manager = this;
#endif
            base.Awake();
        }

        protected override void Start()
        {
            base.Start();
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            // Cluster client which will be used by map server to connect to cluster server
            ClusterClient = new ClusterClient(this);
            ClusterClient.onResponseAppServerRegister = OnResponseAppServerRegister;
            ClusterClient.onResponseAppServerAddress = OnResponseAppServerAddress;
            ClusterClient.onPlayerCharacterRemoved = OnPlayerCharacterRemoved;
            ClusterClient.onKickUser = KickUser;
            ClusterClient.RegisterResponseHandler<RequestSpawnMapMessage, ResponseSpawnMapMessage>(MMORequestTypes.SpawnMap);
            ClusterClient.RegisterRequestHandler<RequestForceDespawnCharacterMessage, EmptyMessage>(MMORequestTypes.ForceDespawnCharacter, HandleRequestForceDespawnCharacter);
            ClusterClient.RegisterRequestHandler<RequestSpawnMapMessage, ResponseSpawnMapMessage>(MMORequestTypes.RunMap, HandleRequestRunMap);
            ClusterClient.RegisterRequestHandler<RequestFindOnlineUserMessage, ResponseFindOnlineUserMessage>(MMORequestTypes.FindOnlineUser, HandleFindOnlineUser);
            ClusterClient.RegisterMessageHandler(MMOMessageTypes.Chat, HandleChat);
            ClusterClient.RegisterMessageHandler(MMOMessageTypes.DataPatchReload, HandleDataPatchReload);
            ClusterClient.RegisterMessageHandler(MMOMessageTypes.UpdateMapUser, HandleUpdateMapUser);
            ClusterClient.RegisterMessageHandler(MMOMessageTypes.UpdatePartyMember, HandleUpdatePartyMember);
            ClusterClient.RegisterMessageHandler(MMOMessageTypes.UpdateParty, HandleUpdateParty);
            ClusterClient.RegisterMessageHandler(MMOMessageTypes.UpdateGuildMember, HandleUpdateGuildMember);
            ClusterClient.RegisterMessageHandler(MMOMessageTypes.UpdateGuild, HandleUpdateGuild);
#endif
        }

        protected override void Update()
        {
            base.Update();

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            float currentTime = Time.unscaledTime;
            if (IsServer)
            {
                ClusterClient.Update();

                if (IsAllocate)
                {
                    // Stll not running yet, so it won't allow anyone to enter this map-server, so it won't save any data too
                    return;
                }

                // Data Updating
                DataUpdater.ProceedSaving();

                if (IsInstanceMap())
                {
                    // Quitting application when no players
                    if (Players.Count > 0)
                        _terminatingTime = currentTime;
                    else if (currentTime - _terminatingTime >= TERMINATE_INSTANCE_DELAY)
                        Application.Quit();
                }

                if (currentTime - _lastUpdateUserCountTime >= UPDATE_USER_COUNT_DELAY)
                {
                    _lastUpdateUserCountTime = currentTime;
                    ClusterClient.SendPacket(0, DeliveryMethod.ReliableUnordered, MMOMessageTypes.UpdateUserCount, (writer) => writer.Put(new UpdateUserCountMessage()
                    {
                        currentUsers = ServerUserHandlers.PlayerCharactersCount,
                        maxUsers = maxConnections,
                    }));
                }

                // Reload cached parties/guilds
                foreach (var kv in _loadedPartyTimes)
                {
                    if (currentTime - kv.Value > PARTY_CACHE_EXPIRING && !_loadingPartyIds.Contains(kv.Key))
                    {
                        LoadPartyRoutine(kv.Key).Forget();
                    }
                }
                foreach (var kv in _loadedGuildTimes)
                {
                    if (currentTime - kv.Value > GUILD_CACHE_EXPIRING && !_loadingGuildIds.Contains(kv.Key))
                    {
                        LoadGuildRoutine(kv.Key).Forget();
                    }
                }
            }
#endif
        }

        protected override void Clean()
        {
            base.Clean();
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            _mapServerConnectionIdsBySceneName.Clear();
            _instanceMapServerConnectionIdsByInstanceId.Clear();
            _socialCharactersByUserId.Clear();
            _pendingSpawnPlayerCharactersByUserId.Clear();
            _loadingStorageIds.Clear();
            _loadingPartyIds.Clear();
            _loadedPartyTimes.Clear();
            _loadingGuildIds.Clear();
            _loadedGuildTimes.Clear();
            savingStorageIds.Clear();
            savingCharacters.Clear();
            savingBuildings.Clear();
            cancellingReserveStorageCharacterIds.Clear();
            storageUsers.Clear();
            DataUpdater.Clean();
#endif
        }

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        protected override void UpdateOnlineCharacter(BasePlayerCharacterEntity playerCharacterEntity)
        {
            // Set user data to map server
            SocialCharacterData userData = SocialCharacterData.Create(playerCharacterEntity);
            _socialCharactersByUserId[userData.userId] = userData;
            // Add map user to cluster server
            if (ClusterClient.IsNetworkActive)
                UpdateMapUser(ClusterClient, UpdateUserCharacterMessage.UpdateType.Online, userData);
            base.UpdateOnlineCharacter(playerCharacterEntity);
        }
#endif

        public async void ProceedBeforeQuit()
        {
            if (ProceedingBeforeQuit)
                return;
            ProceedingBeforeQuit = true;
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            foreach (BasePlayerCharacterEntity playerCharacter in ServerUserHandlers.GetPlayerCharacters())
            {
                if (playerCharacter == null) continue;
                await DatabaseClient.UpdateCharacterAsync(new UpdateCharacterReq()
                {
                    State = TransactionUpdateCharacterState.All,
                    CharacterData = playerCharacter.CloneTo(new PlayerCharacterData()),
                    DeleteStorageReservation = true,
                });
            }
            foreach (BuildingEntity buildingEntity in ServerBuildingHandlers.GetBuildings())
            {
                if (buildingEntity == null) continue;
                await DatabaseClient.UpdateBuildingAsync(new UpdateBuildingReq()
                {
                    ChannelId = ChannelId,
                    MapName = CurrentMapInfo.Id,
                    BuildingData = buildingEntity.CloneTo(new BuildingSaveData())
                });
            }
#endif
            await UniTask.Yield();
            ReadyToQuit = true;
            // Request to quit again
            Application.Quit();
        }

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        public override void RegisterPlayerCharacter(long connectionId, BasePlayerCharacterEntity playerCharacterEntity)
        {
            // Set user data to map server
            SocialCharacterData userData = SocialCharacterData.Create(playerCharacterEntity);
            _socialCharactersByUserId[userData.userId] = userData;
            // Add map user to cluster server
            if (ClusterClient.IsNetworkActive)
                UpdateMapUser(ClusterClient, UpdateUserCharacterMessage.UpdateType.Add, userData);
            base.RegisterPlayerCharacter(connectionId, playerCharacterEntity);
        }
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        public override void UnregisterPlayerCharacter(long connectionId)
        {
            // Send remove character from map server
            if (ServerUserHandlers.TryGetPlayerCharacter(connectionId, out IPlayerCharacterData playerCharacter))
            {
                _socialCharactersByUserId.TryRemove(playerCharacter.UserId, out _);
                // Remove map user from cluster server
                if (ClusterClient.IsNetworkActive)
                    UpdateMapUser(ClusterClient, UpdateUserCharacterMessage.UpdateType.Remove, SocialCharacterData.Create(playerCharacter));
            }
            base.UnregisterPlayerCharacter(connectionId);
        }
#endif

        public override void OnClientDisconnected(DisconnectReason reason, SocketError socketError, byte[] data)
        {
            GameInstance.UserId = string.Empty;
            GameInstance.AccessToken = string.Empty;
            base.OnClientDisconnected(reason, socketError, data);
        }

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        public override void UnregisterUserIdAndAccessToken(long connectionId)
        {
            if (ServerUserHandlers.TryGetUserId(connectionId, out string userId))
            {
                // A character entity here was kept for this user, who entered again and is leaving before taking it over
                if (_pendingSpawnPlayerCharactersByUserId.TryRemove(userId, out IPlayerCharacterData pendingPlayerCharacter) &&
                    pendingPlayerCharacter is BasePlayerCharacterEntity keptPlayerCharacterEntity)
                    DespawnKeptPlayerCharacter(userId, keptPlayerCharacterEntity);
                storageUsers.TryRemove(userId, out _);
            }
            base.UnregisterUserIdAndAccessToken(connectionId);
        }
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        public override async void OnPeerDisconnected(long connectionId, DisconnectReason reason, SocketError socketError)
        {
            base.OnPeerDisconnected(connectionId, reason, socketError);
            proceedingConnectionIds.TryRemove(connectionId);
            await SaveAndDespawnPlayerCharacter(connectionId, false);
        }
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        public override void OnStopServer()
        {
            base.OnStopServer();
            ClusterClient.OnAppStop();
        }
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        protected override async UniTask PreSpawnEntities()
        {
            // Spawn buildings
            if (!IsAllocate)
            {
                // Load buildings
                BuildingEntity tempBuildingEntity;
                BuildingEntity[] inSceneBuildings = FindObjectsByType<BuildingEntity>(FindObjectsSortMode.None);
                Dictionary<string, BuildingEntity> initializingBuildingDicts = new Dictionary<string, BuildingEntity>();
                for (int i = 0; i < inSceneBuildings.Length; ++i)
                {
                    tempBuildingEntity = inSceneBuildings[i];
                    // Add updater if it is not existed
                    if (!tempBuildingEntity.TryGetComponent<BuildingDataUpdater>(out _))
                        tempBuildingEntity.gameObject.AddComponent<BuildingDataUpdater>();
                    initializingBuildingDicts.Add(tempBuildingEntity.Id, tempBuildingEntity);
                }
                if (!IsInstanceMap())
                {
                    // Don't load buildings if it's instance map
                    HashSet<StorageId> loadingStorageIds = new HashSet<StorageId>();
                    DatabaseApiResult<BuildingsResp> buildingsResp;
                    do
                    {
                        buildingsResp = await DatabaseClient.GetBuildingsAsync(new GetBuildingsReq()
                        {
                            ChannelId = ChannelId,
                            MapName = CurrentMapInfo.Id,
                        });
                    } while (!buildingsResp.IsSuccess);
                    List<BuildingSaveData> buildings = buildingsResp.Response.List;
                    foreach (BuildingSaveData building in buildings)
                    {
                        if (building.IsSceneObject && initializingBuildingDicts.TryGetValue(building.Id, out BuildingEntity inSceneBuilding))
                        {
                            if (building.CurrentHp <= 0)
                            {
                                initializingBuildingDicts.Remove(building.Id);
                                inSceneBuilding.NetworkDestroy();
                                continue;
                            }
                            initializingBuildingDicts.Remove(building.Id);
                            inSceneBuilding.CurrentHp = building.CurrentHp;
                            GameInstance.ServerBuildingHandlers.AddBuilding(inSceneBuilding.Id, inSceneBuilding);
                            if (inSceneBuilding is StorageEntity)
                                loadingStorageIds.Add(new StorageId(StorageType.Building, inSceneBuilding.Id));
                        }
                        else
                        {
                            BuildingEntity buildingEntity = await CreateBuildingEntity(building, true);
                            if (buildingEntity is StorageEntity)
                                loadingStorageIds.Add(new StorageId(StorageType.Building, buildingEntity.Id));
                        }
                        List<UniTask> tasks = new List<UniTask>();
                        // Load building storage
                        foreach (StorageId storageId in loadingStorageIds)
                        {
                            tasks.Add(LoadStorageRoutine(storageId).AsUniTask());
                        }
                        // Wait until all building storage loaded
                        await UniTask.WhenAll(tasks);
                    }
                }
                // Initialize remaining in-scene buildings
                List<UniTask> initialBuildingTasks = new List<UniTask>();
                foreach (BuildingEntity initializingBuilding in initializingBuildingDicts.Values)
                {
                    initializingBuilding.InitSceneObject();
                    GameInstance.ServerBuildingHandlers.AddBuilding(initializingBuilding.Id, initializingBuilding);
                    if (IsInstanceMap())
                        continue;
                    initialBuildingTasks.Add(DatabaseClient.CreateBuildingAsync(new CreateBuildingReq()
                    {
                        ChannelId = ChannelId,
                        MapName = CurrentMapInfo.Id,
                        BuildingData = initializingBuilding.CloneTo(new BuildingSaveData()),
                    }));
                    if (initializingBuilding is StorageEntity)
                    {
                        StorageId storageId = new StorageId(StorageType.Building, initializingBuilding.Id);
                        initialBuildingTasks.Add(DatabaseClient.UpdateStorageItemsAsync(new UpdateStorageItemsReq()
                        {
                            StorageType = storageId.storageType,
                            StorageOwnerId = storageId.storageOwnerId,
                            StorageItems = ServerStorageHandlers.GetStorageItems(storageId),
                        }));
                    }
                }
                await UniTask.WhenAll(initialBuildingTasks);
            }
        }
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        protected override UniTask PostSpawnEntities()
        {
            ClusterClient.OnAppStart();
            return UniTask.CompletedTask;
        }
#endif

        #region Character spawn function
        public override void SerializeEnterGameData(NetDataWriter writer)
        {
            writer.Put(GameInstance.UserId);
            writer.Put(GameInstance.AccessToken);
            writer.Put(GameInstance.SelectedCharacterId);
        }

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        public override async UniTask<bool> DeserializeEnterGameData(uint requestId, long connectionId, EnterGameRequestMessage request, NetDataReader reader)
        {
            if (IsAllocate)
            {
                _enterGameRequestResponseMessages[requestId] = UITextKeys.UI_ERROR_APP_NOT_READY;
                return false;
            }

            if (request.packetVersion != PacketVersion())
            {
                _enterGameRequestResponseMessages[requestId] = UITextKeys.UI_ERROR_INVALID_PACKET_VERSION;
                return false;
            }

            string userId = reader.GetString();
            string accessToken = reader.GetString();
            string selectCharacterId = reader.GetString();

            UITextKeys validatePlayerMessage = await ValidatePlayerConnection(connectionId, userId, accessToken, selectCharacterId);
            if (validatePlayerMessage != UITextKeys.NONE)
            {
                _enterGameRequestResponseMessages[requestId] = validatePlayerMessage;
                return false;
            }

            BasePlayerCharacterEntity spawnedCharacterEntity = null;
            if (_despawningPlayerCharacterCancellations.TryRemove(userId, out ObjectWithCancellationTokenSource<BasePlayerCharacterEntity> cancellationTokenSource))
            {
                // No despawning character
                spawnedCharacterEntity = cancellationTokenSource.Object;
                if (!cancellationTokenSource.IsCancellationRequested)
                {
                    cancellationTokenSource.Cancel();
                    cancellationTokenSource.Dispose();
                }
            }

            UnregisterPlayerCharacterByUserId(userId);
            UnregisterUserIdAndAccessTokenByUserId(userId);
            // Unregister player
            UnregisterPlayerCharacter(connectionId);
            UnregisterUserIdAndAccessToken(connectionId);
            // Register player access
            RegisterUserIdAndAccessToken(connectionId, userId, accessToken);

            if (spawnedCharacterEntity == null)
            {
                // Prepare player character data
                DatabaseApiResult<CharacterResp> characterResp = await DatabaseClient.GetCharacterAsync(new GetCharacterReq()
                {
                    UserId = userId,
                    CharacterId = selectCharacterId
                });
                if (!characterResp.IsSuccess)
                {
                    _enterGameRequestResponseMessages[requestId] = UITextKeys.UI_ERROR_CHARACTER_NOT_FOUND;
                    return false;
                }
                PlayerCharacterData playerCharacterData = characterResp.Response.CharacterData;

                // If it is not allow this character data, kick the player
                if (!playerCharacterData.TryGetEntityPrefab(out _, out _)
#if !DISABLE_ADDRESSABLES
                    && !playerCharacterData.TryGetEntityAddressablePrefab(out _, out _)
#endif
                    )
                {
                    if (LogError)
                        Logging.LogError(LogTag, $"Cannot find player character with entity Id: {playerCharacterData.EntityId}");
                    _enterGameRequestResponseMessages[requestId] = UITextKeys.UI_ERROR_INVALID_CHARACTER_ENTITY;
                    return false;
                }

                // Set proper spawn position
                if (!IsInstanceMap())
                {
                    CurrentMapInfo.GetEnterMapPoint(playerCharacterData, out string mapName, out Vector3 position, out Vector3 rotation);
                    playerCharacterData.CurrentMapName = mapName;
                    playerCharacterData.CurrentPosition = position;
                    playerCharacterData.CurrentRotation = rotation;
                }

                _pendingSpawnPlayerCharactersByUserId[userId] = playerCharacterData;
            }
            else
            {
                _pendingSpawnPlayerCharactersByUserId[userId] = spawnedCharacterEntity;
            }
            return true;
        }
#endif

        protected override void HandleEnterGameResponse(ResponseHandlerData responseHandler, AckResponseCode responseCode, EnterGameResponseMessage response)
        {
            base.HandleEnterGameResponse(responseHandler, responseCode, response);
            if (responseCode == AckResponseCode.Success)
            {
                // Disconnect from central server when accepted by map server
                MMOClientInstance.Singleton.StopCentralClient();
            }
        }

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        public override UniTask<bool> DeserializeClientReadyData(uint requestId, long connectionId, NetDataReader reader, LiteNetLibIdentity playerIdentity)
        {
            if (IsAllocate)
            {
                _clientReadyRequestResponseMessages[requestId] = UITextKeys.UI_ERROR_APP_NOT_READY;
                return UniTask.FromResult(false);
            }
            if (!ServerUserHandlers.TryGetUserId(connectionId, out string userId))
            {
                _clientReadyRequestResponseMessages[requestId] = UITextKeys.UI_ERROR_USER_NOT_FOUND;
                return UniTask.FromResult(false);
            }
            if (!ServerUserHandlers.TryGetAccessToken(connectionId, out string accessToken))
            {
                _clientReadyRequestResponseMessages[requestId] = UITextKeys.UI_ERROR_INVALID_USER_TOKEN;
                return UniTask.FromResult(false);
            }
            if (!_pendingSpawnPlayerCharactersByUserId.TryRemove(userId, out IPlayerCharacterData data))
            {
                _clientReadyRequestResponseMessages[requestId] = UITextKeys.UI_ERROR_CHARACTER_NOT_FOUND;
                return UniTask.FromResult(false);
            }
            SetPlayerReadyRoutine(connectionId, userId, accessToken, data).Forget();
            return UniTask.FromResult(true);
        }
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        private async UniTask<UITextKeys> ValidatePlayerConnection(long connectionId, string userId, string accessToken, string selectCharacterId)
        {
            if (!IsServerReadyToInstantiateObjects())
            {
                if (LogError)
                    Logging.LogError(LogTag, $"Not ready to spawn player: {userId}, user must see map server is not ready, how can this guy reach here? :P.");
                return UITextKeys.UI_ERROR_APP_NOT_READY;
            }

            DatabaseApiResult<ValidateAccessTokenResp> validateAccessTokenResp = await DatabaseClient.ValidateAccessTokenAsync(new ValidateAccessTokenReq()
            {
                UserId = userId,
                AccessToken = accessToken,
            });

            if (!validateAccessTokenResp.IsSuccess || !validateAccessTokenResp.Response.IsPass)
            {
                if (LogError)
                    Logging.LogError(LogTag, $"Invalid access token for user: {userId}");
                return UITextKeys.UI_ERROR_INVALID_USER_TOKEN;
            }

            if (ServerUserHandlers.TryGetConnectionIdByUserId(userId, out _))
            {
                if (LogError)
                    Logging.LogError(LogTag, $"User trying to hack?: {userId}, connection already registered.");
                return UITextKeys.UI_ERROR_USER_IS_ALREADY_ONLINE;
            }

            if (ServerUserHandlers.TryGetPlayerCharacter(connectionId, out _))
            {
                if (LogError)
                    Logging.LogError(LogTag, $"User trying to hack?: {userId}, character already registered.");
                return UITextKeys.UI_ERROR_CHARACTER_IS_ALREADY_ONLINE;
            }

            return UITextKeys.NONE;
        }
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        private async UniTaskVoid SetPlayerReadyRoutine(long connectionId, string userId, string accessToken, IPlayerCharacterData playerCharacterData)
        {
            // If data is empty / no selected character, kick the player
            if (playerCharacterData == null)
            {
                if (LogError)
                    Logging.LogError(LogTag, $"No selected character for user: {userId}");
                KickClient(connectionId, UITextKeys.UI_ERROR_KICKED_FROM_SERVER);
                return;
            }

            if (playerCharacterData is BasePlayerCharacterEntity playerCharacterEntity)
            {
                // NOTE: This may not required, but to make sure the data is updated, reload its relates data
                await LoadPlayerCharacterEntityRelatesData(connectionId, playerCharacterEntity, userId, accessToken);

                // Make sure that player does not exit before character data loaded, the character would belong to nobody
                if (!ContainsConnectionId(connectionId))
                {
                    DespawnKeptPlayerCharacter(userId, playerCharacterEntity);
                    return;
                }

                // Switch owner
                playerCharacterEntity.SetOwnerClient(connectionId);

                // Register player character entity to the server
                RegisterPlayerCharacter(connectionId, playerCharacterEntity);

                // Notify clients that this character is spawn or dead
                if (!playerCharacterEntity.IsDead())
                    playerCharacterEntity.CallRpcOnRespawn();
                else
                    playerCharacterEntity.CallRpcOnDead();
            }
            else
            {

                // Spawn character entity and set its data
                Vector3 characterPosition = playerCharacterData.CurrentPosition;
                Quaternion characterRotation = Quaternion.Euler(playerCharacterData.CurrentRotation);
                if (IsInstanceMap())
                {
                    characterPosition = MapInstanceWarpToPosition;
                    if (MapInstanceWarpOverrideRotation)
                        characterRotation = Quaternion.Euler(MapInstanceWarpToRotation);
                }

                if (GameInstance.Singleton.DimensionType == DimensionType.Dimension2D)
                    characterRotation = Quaternion.identity;

                // NOTE: entity ID is a hash asset ID :)
                int metaDataId;
                LiteNetLibIdentity spawnObj = Assets.GetObjectInstance(
                    GameInstance.GetPlayerCharacterEntityHashAssetId(playerCharacterData.EntityId, out metaDataId),
                    characterPosition,
                    characterRotation);

                // Set current character data
                playerCharacterEntity = spawnObj.GetComponent<BasePlayerCharacterEntity>();
                GameInstance.SetupByMetaData(playerCharacterEntity, metaDataId);
                playerCharacterData.CloneTo(playerCharacterEntity);

                await LoadPlayerCharacterEntityRelatesData(connectionId, playerCharacterEntity, userId, accessToken);

                // Force make caches, to calculate current stats to fill empty slots items
                playerCharacterEntity.ForceMakeCaches();
                playerCharacterEntity.FillEmptySlots();

                List<CharacterBuff> summonBuffs = new List<CharacterBuff>();
                if (!playerCharacterEntity.IsDead())
                {
                    // Summon saved summons
                    DatabaseApiResult<GetSummonBuffsResp> summonBuffsResp = await DatabaseClient.GetSummonBuffsAsync(new GetSummonBuffsReq()
                    {
                        CharacterId = playerCharacterEntity.Id,
                    });
                    if (!summonBuffsResp.IsSuccess)
                    {
                        Assets.DestroyObjectInstance(spawnObj);
                        KickClient(connectionId, UITextKeys.UI_ERROR_KICKED_FROM_SERVER);
                        return;
                    }
                    summonBuffs.AddRange(summonBuffsResp.Response.SummonBuffs);
                }

                // Make sure that player does not exit before character data loaded
                if (!ContainsConnectionId(connectionId))
                {
                    Assets.DestroyObjectInstance(spawnObj);
                    KickClient(connectionId, UITextKeys.UI_ERROR_KICKED_FROM_SERVER);
                    return;
                }

                // Make sure that there is no another player, enter the game with the character yet (prevent nested login)
                if (_socialCharactersByUserId.ContainsKey(playerCharacterEntity.UserId))
                {
                    Assets.DestroyObjectInstance(spawnObj);
                    KickClient(connectionId, UITextKeys.UI_ERROR_KICKED_FROM_SERVER);
                    return;
                }

                // Spawn the character
                Assets.NetworkSpawn(spawnObj, 0, connectionId);

                // Register player character entity to the server
                RegisterPlayerCharacter(connectionId, playerCharacterEntity);

                // Don't destroy player character entity when disconnect
                playerCharacterEntity.Identity.DoNotDestroyWhenDisconnect = true;

                // Notify clients that this character is spawn or dead
                if (!playerCharacterEntity.IsDead())
                {
                    playerCharacterEntity.CallRpcOnRespawn();
                    // Summon mount
                    playerCharacterEntity.SpawnMount(
                        playerCharacterEntity.Mount.type,
                        playerCharacterEntity.Mount.sourceId,
                        playerCharacterEntity.Mount.mountRemainsDuration,
                        playerCharacterEntity.Mount.level,
                        playerCharacterEntity.Mount.currentHp);
                    // Summon monsters
                    for (int i = 0; i < playerCharacterEntity.Summons.Count; ++i)
                    {
                        CharacterSummon summon = playerCharacterEntity.Summons[i];
                        summon.Summon(playerCharacterEntity, summon.level, summon.summonRemainsDuration, summon.exp, summon.currentHp, summon.currentMp);
                        for (int j = 0; j < summonBuffs.Count; ++j)
                        {
                            if (summonBuffs[j].id.StartsWith(i.ToString()))
                            {
                                summon.CacheEntity.Buffs.Add(summonBuffs[j]);
                                summonBuffs.RemoveAt(j);
                                j--;
                            }
                        }
                        playerCharacterEntity.Summons[i] = summon;
                    }
                }
                else
                {
                    playerCharacterEntity.CallRpcOnDead();
                }
            }

            // Add updater if it is not existed
            if (!playerCharacterEntity.TryGetComponent<PlayerCharacterDataUpdater>(out _))
                playerCharacterEntity.gameObject.AddComponent<PlayerCharacterDataUpdater>();
        }

        protected virtual async UniTask LoadPlayerCharacterEntityRelatesData(long connectionId, BasePlayerCharacterEntity playerCharacterEntity, string userId, string accessToken)
        {
            // Set currencies
            // Gold
            DatabaseApiResult<GoldResp> getGoldResp = await DatabaseClient.GetGoldAsync(new GetGoldReq()
            {
                UserId = userId,
            });
            if (!getGoldResp.IsSuccess)
            {
                playerCharacterEntity.NetworkDestroy();
                KickClient(connectionId, UITextKeys.UI_ERROR_KICKED_FROM_SERVER);
                return;
            }
            playerCharacterEntity.UserGold = getGoldResp.Response.Gold;
            // Cash
            DatabaseApiResult<CashResp> getCashResp = await DatabaseClient.GetCashAsync(new GetCashReq()
            {
                UserId = userId,
            });
            if (!getCashResp.IsSuccess)
            {
                playerCharacterEntity.NetworkDestroy();
                KickClient(connectionId, UITextKeys.UI_ERROR_KICKED_FROM_SERVER);
                return;
            }
            playerCharacterEntity.UserCash = getCashResp.Response.Cash;

            // Set user Id
            playerCharacterEntity.UserId = userId;

            // Load user level
            DatabaseApiResult<GetUserLevelResp> getUserLevelResp = await DatabaseClient.GetUserLevelAsync(new GetUserLevelReq()
            {
                UserId = userId,
            });
            if (!getUserLevelResp.IsSuccess)
            {
                playerCharacterEntity.NetworkDestroy();
                KickClient(connectionId, UITextKeys.UI_ERROR_KICKED_FROM_SERVER);
                return;
            }
            playerCharacterEntity.UserLevel = getUserLevelResp.Response.UserLevel;

            // Load party data, if this map-server does not have party data
            if (playerCharacterEntity.PartyId > 0)
            {
                if (!ServerPartyHandlers.ContainsParty(playerCharacterEntity.PartyId))
                    await LoadPartyRoutine(playerCharacterEntity.PartyId);
                if (ServerPartyHandlers.TryGetParty(playerCharacterEntity.PartyId, out PartyData party))
                {
                    ServerGameMessageHandlers.SendSetFullPartyData(connectionId, party);
                }
                else
                {
                    playerCharacterEntity.ClearParty();
                }
            }

            // Load guild data, if this map-server does not have guild data
            if (playerCharacterEntity.GuildId > 0)
            {
                if (!ServerGuildHandlers.ContainsGuild(playerCharacterEntity.GuildId))
                    await LoadGuildRoutine(playerCharacterEntity.GuildId);
                if (ServerGuildHandlers.TryGetGuild(playerCharacterEntity.GuildId, out GuildData guild))
                {
                    playerCharacterEntity.GuildRole = guild.GetMemberRole(playerCharacterEntity.Id);
                    foreach (KeyValuePair<int, int> kv in guild.skillLevels)
                    {
                        playerCharacterEntity.GuildSkills.Add(CharacterSkill.Create(kv.Key, kv.Value));
                    }
                    ServerGameMessageHandlers.SendSetFullGuildData(connectionId, guild);
                }
                else
                {
                    playerCharacterEntity.ClearGuild();
                }
            }

            // Load storage
            StorageId storageId = new StorageId(StorageType.Player, userId);
            await LoadStorageRoutine(storageId);
        }
#endif
        #endregion

        #region Network message handlers
        protected override void HandleWarpAtClient(MessageHandlerData messageHandler)
        {
            MMOWarpMessage message = messageHandler.ReadMessage<MMOWarpMessage>();
            bool tempLoadOfflineSceneOnClientStop = loadOfflineSceneWhenClientStopped;
            loadOfflineSceneWhenClientStopped = false;
            StopClient();
            StartClient(message.networkAddress, message.networkPort);
            loadOfflineSceneWhenClientStopped = tempLoadOfflineSceneOnClientStop;
        }

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        protected override async void HandleChatAtServer(MessageHandlerData messageHandler)
        {
            ChatMessage message = messageHandler.ReadMessage<ChatMessage>().FillChannelId();
            if (messageHandler.ConnectionId >= 0 && message.sendByServer)
            {
                // This message should be sent by server but its connection >= 0, which means it is not a server ;)
                return;
            }
            // Get character
            IPlayerCharacterData playerCharacter = null;
            if (message.sendByServer)
            {
                // Chat sent by server, don't use connection ID to get character, use sender name instead
                // But still continue to enter chat if there is no character found (because it is server)
                ServerUserHandlers.TryGetPlayerCharacterByName(message.senderName, out playerCharacter);
            }
            else if (!ServerUserHandlers.TryGetPlayerCharacter(messageHandler.ConnectionId, out playerCharacter) ||
                !SanitizeClientChatMessage(ref message, playerCharacter))
            {
                // Not allow to enter chat. Sender is resolved by connection, never by client-sent name
                return;
            }
            // Setup some data if it can find a character (before profanity, so mute/kick hit the real sender)
            if (playerCharacter != null)
            {
                message.senderId = playerCharacter.Id;
                message.senderUserId = playerCharacter.UserId;
                message.senderName = playerCharacter.CharacterName;
                // Set guild data
                if (ServerGuildHandlers.TryGetGuild(playerCharacter.GuildId, out GuildData guildData))
                {
                    message.guildId = playerCharacter.GuildId;
                    message.guildName = guildData.guildName;
                }
            }
            // Profanity detection
            ProfanityDetectResult profanityDetectResult = await ChatProfanityDetector.Proceed(message.message);
            if (profanityDetectResult.shouldMutePlayer)
            {
                GameInstance.ServerUserHandlers.MuteCharacterByName(message.senderName, profanityDetectResult.muteMinutes);
                return;
            }
            if (profanityDetectResult.shouldKickPlayer)
            {
                KickUser(message.senderUserId, UITextKeys.UI_ERROR_KICKED_FROM_SERVER);
                return;
            }
            message.message = profanityDetectResult.message;
            // Character muted?
            if (!message.sendByServer && playerCharacter != null)
            {
                if (playerCharacter.IsMuting())
                {
                    if (ServerUserHandlers.TryGetConnectionIdById(playerCharacter.Id, out long connectionId))
                        ServerGameMessageHandlers.SendGameMessage(connectionId, UITextKeys.UI_ERROR_CHAT_MUTED);
                    return;
                }
                if (ServerChatHandlers.ChatTooFast(playerCharacter.Id))
                {
                    ServerChatHandlers.ChatFlooded(playerCharacter.Id);
                    if (ServerUserHandlers.TryGetConnectionIdById(playerCharacter.Id, out long connectionId))
                        ServerGameMessageHandlers.SendGameMessage(connectionId, UITextKeys.UI_ERROR_CHAT_ENTER_TOO_FAST);
                    return;
                }
            }
            // Send GM command
            if (message.sendByServer || (playerCharacter is BasePlayerCharacterEntity playerCharacterEntity &&
                CurrentGameInstance.GMCommands.IsGMCommand(message.message, out string gmCommand) &&
                CurrentGameInstance.GMCommands.CanUseGMCommand(playerCharacterEntity.UserLevel, gmCommand)))
            {
                // If it's GM command and senderName's user level > 0, handle gm commands
                // Send GM command to cluster server to broadcast to other servers later
                if (ClusterClient.IsNetworkActive)
                {
                    ClusterClient.SendPacket(0, DeliveryMethod.ReliableUnordered, MMOMessageTypes.Chat, (writer) =>
                    {
                        writer.PutValue(message);
                    });
                }
                return;
            }
            // Local chat will processes immediately, not have to be sent to cluster server except some GM commands
            if (message.channel == ChatChannel.Local)
            {
                ServerChatHandlers.OnChatMessage(message);
                ServerLogHandlers.LogEnterChat(message);
                return;
            }
            // Chat messages for other chat channels will be sent to cluster server, then cluster server will pass it to other map-servers to send to clients
            if (message.channel == ChatChannel.System)
            {
                if (ServerChatHandlers.CanSendSystemAnnounce(message.senderName))
                {
                    if (ClusterClient.IsNetworkActive)
                    {
                        ClusterClient.SendPacket(0, DeliveryMethod.ReliableUnordered, MMOMessageTypes.Chat, (writer) =>
                        {
                            writer.PutValue(message);
                        });
                        ServerLogHandlers.LogEnterChat(message);
                    }
                }
                return;
            }
            // Broadcasting to other servers
            if (ClusterClient.IsNetworkActive)
            {
                ClusterClient.SendPacket(0, DeliveryMethod.ReliableUnordered, MMOMessageTypes.Chat, (writer) =>
                {
                    writer.PutValue(message);
                });
                ServerLogHandlers.LogEnterChat(message);
            }
        }
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        private void OnResponseAppServerRegister(AckResponseCode responseCode)
        {
            if (responseCode != AckResponseCode.Success)
                return;
            UpdateMapUsers(ClusterClient, UpdateUserCharacterMessage.UpdateType.Add);
        }
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        private void OnResponseAppServerAddress(AckResponseCode responseCode, CentralServerPeerInfo peerInfo)
        {
            if (responseCode != AckResponseCode.Success)
                return;
            switch (peerInfo.peerType)
            {
                case CentralServerPeerType.MapServer:
                    if (!string.IsNullOrEmpty(peerInfo.channelId) && !string.IsNullOrEmpty(peerInfo.refId))
                    {
                        string key = peerInfo.GetPeerInfoKey();
                        if (LogInfo)
                            Logging.Log(LogTag, "Register map server: " + key);
                        _mapServerConnectionIdsBySceneName[key] = peerInfo;
                    }
                    break;
                case CentralServerPeerType.InstanceMapServer:
                    if (!string.IsNullOrEmpty(peerInfo.channelId) && !string.IsNullOrEmpty(peerInfo.refId))
                    {
                        string key = peerInfo.GetPeerInfoKey();
                        if (LogInfo)
                            Logging.Log(LogTag, "Register instance map server: " + key);
                        _instanceMapServerConnectionIdsByInstanceId[key] = peerInfo;
                    }
                    break;
            }
        }
#endif

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        private async void OnPlayerCharacterRemoved(string userId, string characterId)
        {
            await SaveAndDespawnPendingPlayerCharacter(userId);
        }
#endif
        #endregion

        #region Request from central server handlers
        internal async UniTaskVoid HandleRequestForceDespawnCharacter(
            RequestHandlerData requestHandler,
            RequestForceDespawnCharacterMessage request,
            RequestProceedResultDelegate<EmptyMessage> result)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            bool despawning = !string.Equals(request.channelId, ChannelId, System.StringComparison.OrdinalIgnoreCase) || IsInstanceMap();
            if (!despawning && _despawningPlayerCharacterCancellations.TryGetValue(request.userId, out ObjectWithCancellationTokenSource<BasePlayerCharacterEntity> cancellation) && 
                !cancellation.IsCancellationRequested && cancellation.Object != null && !string.Equals(request.characterId, cancellation.Object.Id))
                despawning = true;
            if (despawning)
                await SaveAndDespawnPendingPlayerCharacter(request.userId);
            // Always success, because it is just despawning player character, if it not found then it still can be determined that it was despawned
            result.InvokeSuccess(EmptyMessage.Value);
#endif
        }

        internal UniTaskVoid HandleRequestRunMap(
            RequestHandlerData requestHandler,
            RequestSpawnMapMessage request,
            RequestProceedResultDelegate<ResponseSpawnMapMessage> result)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            if (!IsAllocate)
            {
                result.InvokeError(new ResponseSpawnMapMessage()
                {
                    message = UITextKeys.UI_ERROR_APP_NOT_READY,
                });
                return default;
            }

            if (CurrentMapInfo == null || !string.Equals(CurrentMapInfo.Id, request.mapName))
            {
                result.InvokeError(new ResponseSpawnMapMessage()
                {
                    message = UITextKeys.UI_ERROR_INVALID_DATA,
                });
                return default;
            }

            IsAllocate = false;
            ChannelId = request.channelId;
            MapInstanceId = request.instanceId;
            MapInstanceWarpToPosition = request.instanceWarpPosition;
            MapInstanceWarpOverrideRotation = request.instanceWarpOverrideRotation;
            MapInstanceWarpToRotation = request.instanceWarpRotation;
            _terminatingTime = Time.unscaledTime;

            CentralServerPeerInfo peerInfo = new CentralServerPeerInfo()
            {
                peerType = PeerType,
                networkAddress = AppAddress,
                networkPort = AppPort,
                channelId = ChannelId,
                refId = RefId,
                currentUsers = 0,
                maxUsers = maxConnections,
            };
            ClusterClient.RequestAppServerRegister(peerInfo);
            result.InvokeSuccess(new ResponseSpawnMapMessage()
            {
                peerInfo = peerInfo,
            });
#endif
            return default;
        }

        internal UniTaskVoid HandleFindOnlineUser(
            RequestHandlerData requestHandler,
            RequestFindOnlineUserMessage request,
            RequestProceedResultDelegate<ResponseFindOnlineUserMessage> result)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            if (!string.IsNullOrEmpty(request.userId))
            {
                foreach (string userId in ServerUserHandlers.GetUserIds())
                {
                    if (string.Equals(request.userId, userId))
                    {
                        result.InvokeSuccess(new ResponseFindOnlineUserMessage()
                        {
                            userId = request.userId,
                            isFound = true,
                        });
                        return default;
                    }
                }
            }
            result.InvokeSuccess(new ResponseFindOnlineUserMessage()
            {
                userId = request.userId,
                isFound = false,
            });
#endif
            return default;
        }
        #endregion

        #region Social message handlers
        internal async void HandleChat(MessageHandlerData messageHandler)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            ChatMessage message = messageHandler.ReadMessage<ChatMessage>();
            // Handle GM command here, only GM command will be broadcasted as local channel
            if (!CurrentGameInstance.GMCommands.IsGMCommand(message.message, out string gmCommand))
            {
                // Handle only GM command, if it is not GM command then skip
                if (message.channel != ChatChannel.Local)
                    ServerChatHandlers.OnChatMessage(message);
                return;
            }
            if (!message.sendByServer)
            {
                // Validate user if message doesn't send by server
                // Get user level from server to validate user level
                DatabaseApiResult<GetUserLevelResp> resp = await DatabaseClient.GetUserLevelAsync(new GetUserLevelReq()
                {
                    UserId = message.senderUserId,
                });
                if (!resp.IsSuccess)
                {
                    // Error occuring when retreiving user level
                    return;
                }
                if (!CurrentGameInstance.GMCommands.CanUseGMCommand(resp.Response.UserLevel, gmCommand))
                {
                    // User not able to use this command
                    return;
                }
            }
            // Response enter GM command message
            if (!ServerUserHandlers.TryGetPlayerCharacterByName(message.senderName, out BasePlayerCharacterEntity playerCharacterEntity))
            {
                playerCharacterEntity = null;
            }
            string response = await CurrentGameInstance.GMCommands.HandleGMCommand(message.senderName, playerCharacterEntity, message.message);
            if (playerCharacterEntity != null && !string.IsNullOrEmpty(response))
            {
                ServerSendPacket(playerCharacterEntity.ConnectionId, 0, DeliveryMethod.ReliableUnordered, GameNetworkingConsts.Chat, new ChatMessage()
                {
                    channel = ChatChannel.System,
                    message = response,
                });
            }
#endif
        }

        internal void HandleUpdateMapUser(MessageHandlerData messageHandler)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            UpdateUserCharacterMessage message = messageHandler.ReadMessage<UpdateUserCharacterMessage>();
            if (ServerUserHandlers.TryGetConnectionIdByUserId(message.character.userId, out _))
            {
                // This server is already handle this user ID, don't do anything
                return;
            }
            switch (message.type)
            {
                case UpdateUserCharacterMessage.UpdateType.Add:
                    if (!_socialCharactersByUserId.ContainsKey(message.character.userId))
                        _socialCharactersByUserId.TryAdd(message.character.userId, message.character);
                    break;
                case UpdateUserCharacterMessage.UpdateType.Remove:
                    _socialCharactersByUserId.TryRemove(message.character.userId, out _);
                    break;
                case UpdateUserCharacterMessage.UpdateType.Online:
                    if (_socialCharactersByUserId.ContainsKey(message.character.userId))
                    {
                        int socialId;
                        ServerCharacterHandlers.MarkOnlineCharacter(message.character.userId);
                        socialId = message.character.partyId;
                        if (socialId > 0 && ServerPartyHandlers.TryGetParty(socialId, out PartyData party))
                        {
                            party.UpdateMember(message.character);
                            ServerPartyHandlers.SetParty(socialId, party);
                        }
                        socialId = message.character.guildId;
                        if (socialId > 0 && ServerGuildHandlers.TryGetGuild(socialId, out GuildData guild))
                        {
                            guild.UpdateMember(message.character);
                            ServerGuildHandlers.SetGuild(socialId, guild);
                        }
                        _socialCharactersByUserId[message.character.userId] = message.character;
                    }
                    break;
            }
#endif
        }

        internal void HandleUpdatePartyMember(MessageHandlerData messageHandler)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            UpdateSocialMemberMessage message = messageHandler.ReadMessage<UpdateSocialMemberMessage>();
            BasePlayerCharacterEntity playerCharacterEntity;
            if (ServerPartyHandlers.TryGetParty(message.socialId, out PartyData party) && party.UpdateSocialGroupMember(message))
            {
                switch (message.type)
                {
                    case UpdateSocialMemberMessage.UpdateType.Add:
                        if (ServerUserHandlers.TryGetPlayerCharacterById(message.character.id, out playerCharacterEntity))
                        {
                            playerCharacterEntity.PartyId = message.socialId;
                            ServerGameMessageHandlers.SendSetPartyData(playerCharacterEntity.ConnectionId, party);
                            ServerGameMessageHandlers.SendAddPartyMembersToOne(playerCharacterEntity.ConnectionId, party);
                        }
                        ServerGameMessageHandlers.SendAddPartyMemberToMembers(party, message.character);
                        break;
                    case UpdateSocialMemberMessage.UpdateType.Remove:
                        if (ServerUserHandlers.TryGetPlayerCharacterById(message.character.id, out playerCharacterEntity))
                        {
                            playerCharacterEntity.ClearParty();
                            ServerGameMessageHandlers.SendClearPartyData(playerCharacterEntity.ConnectionId, message.socialId);
                        }
                        ServerGameMessageHandlers.SendRemovePartyMemberToMembers(party, message.character.id);
                        break;
                }
            }
#endif
        }

        internal void HandleUpdateParty(MessageHandlerData messageHandler)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            UpdatePartyMessage message = messageHandler.ReadMessage<UpdatePartyMessage>();
            BasePlayerCharacterEntity playerCharacterEntity;
            if (ServerPartyHandlers.TryGetParty(message.id, out PartyData party))
            {
                switch (message.type)
                {
                    case UpdatePartyMessage.UpdateType.ChangeLeader:
                        party.SetLeader(message.characterId);
                        ServerPartyHandlers.SetParty(message.id, party);
                        ServerGameMessageHandlers.SendSetPartyLeaderToMembers(party);
                        break;
                    case UpdatePartyMessage.UpdateType.Setting:
                        party.Setting(message.shareExp, message.shareItem);
                        ServerPartyHandlers.SetParty(message.id, party);
                        ServerGameMessageHandlers.SendSetPartySettingToMembers(party);
                        break;
                    case UpdatePartyMessage.UpdateType.Terminate:
                        foreach (string memberId in party.GetMemberIds())
                        {
                            if (ServerUserHandlers.TryGetPlayerCharacterById(memberId, out playerCharacterEntity))
                            {
                                playerCharacterEntity.ClearParty();
                                ServerGameMessageHandlers.SendClearPartyData(playerCharacterEntity.ConnectionId, message.id);
                            }
                        }
                        ServerPartyHandlers.RemoveParty(message.id);
                        break;
                }
            }
#endif
        }

        internal void HandleUpdateGuildMember(MessageHandlerData messageHandler)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            UpdateSocialMemberMessage message = messageHandler.ReadMessage<UpdateSocialMemberMessage>();
            BasePlayerCharacterEntity playerCharacterEntity;
            if (ServerGuildHandlers.TryGetGuild(message.socialId, out GuildData guild) && guild.UpdateSocialGroupMember(message))
            {
                switch (message.type)
                {
                    case UpdateSocialMemberMessage.UpdateType.Add:
                        if (ServerUserHandlers.TryGetPlayerCharacterById(message.character.id, out playerCharacterEntity))
                        {
                            playerCharacterEntity.GuildId = message.socialId;
                            playerCharacterEntity.GuildRole = guild.GetMemberRole(playerCharacterEntity.Id);
                            ServerGameMessageHandlers.SendSetGuildData(playerCharacterEntity.ConnectionId, guild);
                            ServerGameMessageHandlers.SendAddGuildMembersToOne(playerCharacterEntity.ConnectionId, guild);
                        }
                        ServerGameMessageHandlers.SendAddGuildMemberToMembers(guild, message.character);
                        break;
                    case UpdateSocialMemberMessage.UpdateType.Remove:
                        if (ServerUserHandlers.TryGetPlayerCharacterById(message.character.id, out playerCharacterEntity))
                        {
                            playerCharacterEntity.ClearGuild();
                            ServerGameMessageHandlers.SendClearGuildData(playerCharacterEntity.ConnectionId, message.socialId);
                        }
                        ServerGameMessageHandlers.SendRemoveGuildMemberToMembers(guild, message.character.id);
                        break;
                }
            }
#endif
        }

        internal void HandleUpdateGuild(MessageHandlerData messageHandler)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            UpdateGuildMessage message = messageHandler.ReadMessage<UpdateGuildMessage>();
            BasePlayerCharacterEntity playerCharacterEntity;
            if (ServerGuildHandlers.TryGetGuild(message.id, out GuildData guild))
            {
                switch (message.type)
                {
                    case UpdateGuildMessage.UpdateType.ChangeLeader:
                        guild.SetLeader(message.characterId);
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        if (ServerUserHandlers.TryGetPlayerCharacterById(message.characterId, out playerCharacterEntity))
                            playerCharacterEntity.GuildRole = guild.GetMemberRole(playerCharacterEntity.Id);
                        ServerGameMessageHandlers.SendSetGuildLeaderToMembers(guild);
                        break;
                    case UpdateGuildMessage.UpdateType.SetGuildMessage:
                        guild.guildMessage = message.guildMessage;
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        ServerGameMessageHandlers.SendSetGuildMessageToMembers(guild);
                        break;
                    case UpdateGuildMessage.UpdateType.SetGuildMessage2:
                        guild.guildMessage2 = message.guildMessage;
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        ServerGameMessageHandlers.SendSetGuildMessageToMembers(guild);
                        break;
                    case UpdateGuildMessage.UpdateType.SetGuildRole:
                        guild.SetRole(message.guildRole, message.guildRoleData);
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        foreach (string memberId in guild.GetMemberIds())
                        {
                            if (ServerUserHandlers.TryGetPlayerCharacterById(memberId, out playerCharacterEntity))
                                playerCharacterEntity.GuildRole = guild.GetMemberRole(playerCharacterEntity.Id);
                        }
                        ServerGameMessageHandlers.SendSetGuildRoleToMembers(guild, message.guildRole, message.guildRoleData);
                        break;
                    case UpdateGuildMessage.UpdateType.SetGuildMemberRole:
                        guild.SetMemberRole(message.characterId, message.guildRole);
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        if (ServerUserHandlers.TryGetPlayerCharacterById(message.characterId, out playerCharacterEntity))
                            playerCharacterEntity.GuildRole = guild.GetMemberRole(playerCharacterEntity.Id);
                        ServerGameMessageHandlers.SendSetGuildMemberRoleToMembers(guild, message.characterId, message.guildRole);
                        break;
                    case UpdateGuildMessage.UpdateType.SetSkillLevel:
                        guild.SetSkillLevel(message.dataId, message.level);
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        ServerGameMessageHandlers.SendSetGuildSkillLevelToMembers(guild, message.dataId);
                        break;
                    case UpdateGuildMessage.UpdateType.SetGold:
                        guild.gold = message.gold;
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        ServerGameMessageHandlers.SendSetGuildGoldToMembers(guild);
                        break;
                    case UpdateGuildMessage.UpdateType.SetScore:
                        guild.score = message.score;
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        ServerGameMessageHandlers.SendSetGuildScoreToMembers(guild);
                        break;
                    case UpdateGuildMessage.UpdateType.SetOptions:
                        guild.options = message.options;
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        ServerGameMessageHandlers.SendSetGuildOptionsToMembers(guild);
                        break;
                    case UpdateGuildMessage.UpdateType.SetAutoAcceptRequests:
                        guild.autoAcceptRequests = message.autoAcceptRequests;
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        ServerGameMessageHandlers.SendSetGuildAutoAcceptRequestsToMembers(guild);
                        break;
                    case UpdateGuildMessage.UpdateType.SetRank:
                        guild.rank = message.rank;
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        ServerGameMessageHandlers.SendSetGuildRankToMembers(guild);
                        break;
                    case UpdateGuildMessage.UpdateType.LevelExpSkillPoint:
                        guild.level = message.level;
                        guild.exp = message.exp;
                        guild.skillPoint = message.skillPoint;
                        ServerGuildHandlers.SetGuild(message.id, guild);
                        ServerGameMessageHandlers.SendSetGuildLevelExpSkillPointToMembers(guild);
                        break;
                    case UpdateGuildMessage.UpdateType.Terminate:
                        foreach (string memberId in guild.GetMemberIds())
                        {
                            if (ServerUserHandlers.TryGetPlayerCharacterById(memberId, out playerCharacterEntity))
                            {
                                playerCharacterEntity.ClearGuild();
                                ServerGameMessageHandlers.SendClearGuildData(playerCharacterEntity.ConnectionId, message.id);
                            }
                        }
                        ServerGuildHandlers.RemoveGuild(message.id);
                        break;
                }
            }
#endif
        }
        #endregion

        #region Update map user functions
        private void UpdateMapUsers(LiteNetLibClient transportHandler, UpdateUserCharacterMessage.UpdateType updateType)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            foreach (SocialCharacterData user in _socialCharactersByUserId.Values)
            {
                UpdateMapUser(transportHandler, updateType, user);
            }
#endif
        }

        private void UpdateMapUser(LiteNetLibClient transportHandler, UpdateUserCharacterMessage.UpdateType updateType, SocialCharacterData userData)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            UpdateUserCharacterMessage updateMapUserMessage = new UpdateUserCharacterMessage()
            {
                type = updateType,
                character = userData,
            };
            transportHandler.SendPacket(0, DeliveryMethod.ReliableOrdered, MMOMessageTypes.UpdateMapUser, updateMapUserMessage.Serialize);
#endif
        }
        #endregion

        public async void KickUser(string userId, UITextKeys message)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            if (ServerUserHandlers.TryGetConnectionIdByUserId(userId, out long connectionId))
            {
                KickClient(connectionId, message);
            }
            else
            {
                await SaveAndDespawnPendingPlayerCharacter(userId);
                UnregisterPlayerCharacterByUserId(userId);
                UnregisterUserIdAndAccessTokenByUserId(userId);
            }
#endif
        }

        protected override async UniTaskVoid HandleSafeDisconnectRequest(
            RequestHandlerData requestHandler, EmptyMessage request,
            RequestProceedResultDelegate<EmptyMessage> result)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            await SaveAndDespawnPlayerCharacter(requestHandler.ConnectionId, true);
            result.InvokeSuccess(EmptyMessage.Value);
#endif
        }
    }
}
