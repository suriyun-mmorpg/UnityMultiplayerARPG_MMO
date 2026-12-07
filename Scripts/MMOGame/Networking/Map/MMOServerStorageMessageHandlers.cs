using ConcurrentCollections;
using Cysharp.Threading.Tasks;
using LiteNetLibManager;
using System.Collections.Generic;
using UnityEngine;

namespace MultiplayerARPG.MMO
{
    public partial class MMOServerStorageMessageHandlers : MonoBehaviour, IServerStorageMessageHandlers
    {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        public IDatabaseClient DatabaseClient
        {
            get { return MMOServerInstance.Singleton.DatabaseClient; }
        }

        public MapNetworkManager MapNetworkManager
        {
            get { return BaseGameNetworkManager.Singleton as MapNetworkManager; }
        }
#endif

        public UniTaskVoid HandleRequestOpenStorage(RequestHandlerData requestHandler, RequestOpenStorageMessage request, RequestProceedResultDelegate<ResponseOpenStorageMessage> result)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            if (request.storageType == StorageType.None)
            {
                result.InvokeError(new ResponseOpenStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                });
                return default;
            }
            if (!GameInstance.ServerUserHandlers.TryGetPlayerCharacter(requestHandler.ConnectionId, out IPlayerCharacterData playerCharacter))
            {
                result.InvokeError(new ResponseOpenStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_NOT_LOGGED_IN,
                });
                return default;
            }
            if (request.storageType == StorageType.Guild)
            {
                if (!GameInstance.ServerGuildHandlers.TryGetGuild(playerCharacter.GuildId, out GuildData guildData) || !guildData.CanUseStorage(playerCharacter.Id))
                {
                    result.InvokeError(new ResponseOpenStorageMessage()
                    {
                        message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                    });
                    return default;
                }
            }
            if (!playerCharacter.GetStorageId(request.storageType, 0, out StorageId storageId))
            {
                result.InvokeError(new ResponseOpenStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_STORAGE_NOT_FOUND,
                });
                return default;
            }
            GameInstance.ServerStorageHandlers.OpenStorage(requestHandler.ConnectionId, playerCharacter, null, storageId);
            result.InvokeSuccess(new ResponseOpenStorageMessage());
#endif
            return default;
        }

        public UniTaskVoid HandleRequestCloseStorage(RequestHandlerData requestHandler, EmptyMessage request, RequestProceedResultDelegate<ResponseCloseStorageMessage> result)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            if (!GameInstance.ServerUserHandlers.TryGetPlayerCharacter(requestHandler.ConnectionId, out IPlayerCharacterData playerCharacter))
            {
                result.InvokeError(new ResponseCloseStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_NOT_LOGGED_IN,
                });
                return default;
            }
            GameInstance.ServerStorageHandlers.CloseAllStorages(requestHandler.ConnectionId);
            result.InvokeSuccess(new ResponseCloseStorageMessage());
#endif
            return default;
        }

        public async UniTaskVoid HandleRequestMoveItemFromStorage(RequestHandlerData requestHandler, RequestMoveItemFromStorageMessage request, RequestProceedResultDelegate<ResponseMoveItemFromStorageMessage> result)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            if (!GameInstance.ServerUserHandlers.TryGetPlayerCharacter(requestHandler.ConnectionId, out IPlayerCharacterData playerCharacter))
            {
                result.InvokeError(new ResponseMoveItemFromStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_NOT_LOGGED_IN,
                });
                return;
            }

            string userId = playerCharacter.UserId;
            StorageId storageId = new StorageId(request.storageType, request.storageOwnerId);

            if (!playerCharacter.CanAccessStorage(storageId))
            {
                result.InvokeError(new ResponseMoveItemFromStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                });
                return;
            }

            // Check that the character can move items or not
            BasePlayerCharacterEntity playerCharacterEntity = playerCharacter as BasePlayerCharacterEntity;
            if (playerCharacterEntity != null && !playerCharacterEntity.CanMoveItem())
            {
                result.InvokeError(new ResponseMoveItemFromStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                });
                return;
            }

            if (!AddStorageUser(userId, storageId))
            {
                result.InvokeError(new ResponseMoveItemFromStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                });
                return;
            }
            if (playerCharacterEntity != null)
                playerCharacterEntity.IsUpdatingItems = true;

            List<CharacterItem> storageItems;
            // What a guild's storage held when reading it reserved it for this request; null when nothing is reserved
            List<CharacterItem> reservedStorageItems = null;
            bool isLimitWeight;
            bool isLimitSlot;
            int weightLimit;
            int slotLimit;
            PlayerCharacterData applyingPlayerCharacter = new PlayerCharacterData();
            try
            {
                // Get items from storage
                if (storageId.storageType == StorageType.Guild)
                {
                    if (!await MapNetworkManager.LoadStorageRoutine(storageId))
                    {
                        // Another request has the guild's storage, and kept it for as long as this one waited
                        RemoveStorageUser(userId, storageId, playerCharacterEntity);
                        result.InvokeError(new ResponseMoveItemFromStorageMessage()
                        {
                            message = UITextKeys.UI_ERROR_OTHER_GUILD_MEMBER_ACCESSING_STORAGE,
                        });
                        return;
                    }
                    // Reading a guild's storage reserved it for this request: every way out from here gives it back
                    if (storageId.storageType == StorageType.Guild)
                        reservedStorageItems = new List<CharacterItem>(GameInstance.ServerStorageHandlers.GetStorageItems(storageId));
                }
                storageItems = GameInstance.ServerStorageHandlers.GetStorageItems(storageId);

                // Prepare storage data
                Storage storage = GameInstance.ServerStorageHandlers.GetStorage(storageId, out _);
                isLimitWeight = storage.weightLimit > 0;
                isLimitSlot = storage.slotLimit > 0;
                weightLimit = storage.weightLimit;
                slotLimit = storage.slotLimit;
                // Don't apply data to player character immediately, it should be saved properly before apply the data
                applyingPlayerCharacter = playerCharacter.CloneTo(
                    applyingPlayerCharacter, true, false, false,
                    false, false, true, true, false, false, false,
                    false, false, false, false, false);
                if (!applyingPlayerCharacter.MoveItemFromStorage(storageId, isLimitWeight, weightLimit, isLimitSlot, slotLimit, storageItems, request.storageItemIndex, request.storageItemAmount, request.inventoryType, request.inventoryItemIndex, request.equipSlotIndexOrWeaponSet, out UITextKeys gameMessage))
                {
                    await MapNetworkManager.ReleaseReservedStorage(storageId, reservedStorageItems);
                    RemoveStorageUser(userId, storageId, playerCharacterEntity);
                    result.InvokeError(new ResponseMoveItemFromStorageMessage()
                    {
                        message = gameMessage,
                    });
                    return;
                }
                if (GameInstance.ServerStorageHandlers.WillProceedStorageSaving(storageId.storageType, storageId.storageOwnerId))
                {
                    DatabaseApiResult updateResponse = await DatabaseClient.UpdateStorageAndCharacterItemsAsync(new UpdateStorageAndCharacterItemsReq()
                    {
                        StorageType = storageId.storageType,
                        StorageOwnerId = storageId.storageOwnerId,
                        StorageItems = storageItems,
                        DeleteStorageReservation = reservedStorageItems != null,
                        CharacterId = applyingPlayerCharacter.Id,
                        SelectableWeaponSets = new List<EquipWeapons>(applyingPlayerCharacter.SelectableWeaponSets),
                        EquipItems = new List<CharacterItem>(applyingPlayerCharacter.EquipItems),
                        NonEquipItems = new List<CharacterItem>(applyingPlayerCharacter.NonEquipItems),
                    });
                    if (updateResponse.IsError)
                    {
                        await MapNetworkManager.ReleaseReservedStorage(storageId, reservedStorageItems);
                        RemoveStorageUser(userId, storageId, playerCharacterEntity);
                        result.InvokeError(new ResponseMoveItemFromStorageMessage()
                        {
                            message = UITextKeys.UI_ERROR_INTERNAL_SERVER_ERROR,
                        });
                        return;
                    }
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogError("Unable to move item from storage");
                Debug.LogException(ex);
                await MapNetworkManager.ReleaseReservedStorage(storageId, reservedStorageItems);
                RemoveStorageUser(userId, storageId, playerCharacterEntity);
                result.InvokeError(new ResponseMoveItemFromStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_INTERNAL_SERVER_ERROR,
                });
                return;
            }
            // Apply updated data
            playerCharacter.NonEquipItems = applyingPlayerCharacter.NonEquipItems;
            playerCharacter.EquipItems = applyingPlayerCharacter.EquipItems;
            playerCharacter.SelectableWeaponSets = applyingPlayerCharacter.SelectableWeaponSets;
            GameInstance.ServerStorageHandlers.SetStorageItems(storageId, storageItems);
            GameInstance.ServerStorageHandlers.NotifyStorageItemsUpdated(request.storageType, request.storageOwnerId);
            RemoveStorageUser(userId, storageId, playerCharacterEntity);
            result.InvokeSuccess(new ResponseMoveItemFromStorageMessage());
#endif
            return;
        }

        public async UniTaskVoid HandleRequestMoveItemToStorage(RequestHandlerData requestHandler, RequestMoveItemToStorageMessage request, RequestProceedResultDelegate<ResponseMoveItemToStorageMessage> result)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            if (!GameInstance.ServerUserHandlers.TryGetPlayerCharacter(requestHandler.ConnectionId, out IPlayerCharacterData playerCharacter))
            {
                result.InvokeError(new ResponseMoveItemToStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_NOT_LOGGED_IN,
                });
                return;
            }

            string userId = playerCharacter.UserId;
            StorageId storageId = new StorageId(request.storageType, request.storageOwnerId);

            if (!playerCharacter.CanAccessStorage(storageId))
            {
                result.InvokeError(new ResponseMoveItemToStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                });
                return;
            }

            // Check that the character can move items or not
            BasePlayerCharacterEntity playerCharacterEntity = playerCharacter as BasePlayerCharacterEntity;
            if (playerCharacterEntity != null && !playerCharacterEntity.CanMoveItem())
            {
                result.InvokeError(new ResponseMoveItemToStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                });
                return;
            }

            if (!AddStorageUser(userId, storageId))
            {
                result.InvokeError(new ResponseMoveItemToStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                });
                return;
            }
            if (playerCharacterEntity != null)
                playerCharacterEntity.IsUpdatingItems = true;

            List<CharacterItem> storageItems;
            // What a guild's storage held when reading it reserved it for this request; null when nothing is reserved
            List<CharacterItem> reservedStorageItems = null;
            bool isLimitWeight;
            bool isLimitSlot;
            int weightLimit;
            int slotLimit;
            PlayerCharacterData applyingPlayerCharacter = new PlayerCharacterData();
            try
            {
                // Get items from storage
                if (storageId.storageType == StorageType.Guild)
                {
                    if (!await MapNetworkManager.LoadStorageRoutine(storageId))
                    {
                        // Another request has the guild's storage, and kept it for as long as this one waited
                        RemoveStorageUser(userId, storageId, playerCharacterEntity);
                        result.InvokeError(new ResponseMoveItemToStorageMessage()
                        {
                            message = UITextKeys.UI_ERROR_OTHER_GUILD_MEMBER_ACCESSING_STORAGE,
                        });
                        return;
                    }
                    // Reading a guild's storage reserved it for this request: every way out from here gives it back
                    if (storageId.storageType == StorageType.Guild)
                        reservedStorageItems = new List<CharacterItem>(GameInstance.ServerStorageHandlers.GetStorageItems(storageId));
                }
                storageItems = GameInstance.ServerStorageHandlers.GetStorageItems(storageId);

                // Prepare storage data
                Storage storage = GameInstance.ServerStorageHandlers.GetStorage(storageId, out _);
                isLimitWeight = storage.weightLimit > 0;
                isLimitSlot = storage.slotLimit > 0;
                weightLimit = storage.weightLimit;
                slotLimit = storage.slotLimit;
                // Don't apply data to player character immediately, it should be saved properly before apply the data
                applyingPlayerCharacter = playerCharacter.CloneTo(
                    applyingPlayerCharacter, true, false, false,
                    false, false, true, true, false, false, false,
                    false, false, false, false, false);
                if (!applyingPlayerCharacter.MoveItemToStorage(storageId, isLimitWeight, weightLimit, isLimitSlot, slotLimit, storageItems, request.storageItemIndex, request.inventoryType, request.inventoryItemIndex, request.inventoryItemAmount, request.equipSlotIndexOrWeaponSet, out UITextKeys gameMessage))
                {
                    await MapNetworkManager.ReleaseReservedStorage(storageId, reservedStorageItems);
                    RemoveStorageUser(userId, storageId, playerCharacterEntity);
                    result.InvokeError(new ResponseMoveItemToStorageMessage()
                    {
                        message = gameMessage,
                    });
                    return;
                }
                if (GameInstance.ServerStorageHandlers.WillProceedStorageSaving(storageId.storageType, storageId.storageOwnerId))
                {
                    DatabaseApiResult updateResponse = await DatabaseClient.UpdateStorageAndCharacterItemsAsync(new UpdateStorageAndCharacterItemsReq()
                    {
                        StorageType = storageId.storageType,
                        StorageOwnerId = storageId.storageOwnerId,
                        StorageItems = storageItems,
                        DeleteStorageReservation = reservedStorageItems != null,
                        CharacterId = applyingPlayerCharacter.Id,
                        SelectableWeaponSets = new List<EquipWeapons>(applyingPlayerCharacter.SelectableWeaponSets),
                        EquipItems = new List<CharacterItem>(applyingPlayerCharacter.EquipItems),
                        NonEquipItems = new List<CharacterItem>(applyingPlayerCharacter.NonEquipItems),
                    });
                    if (updateResponse.IsError)
                    {
                        await MapNetworkManager.ReleaseReservedStorage(storageId, reservedStorageItems);
                        RemoveStorageUser(userId, storageId, playerCharacterEntity);
                        result.InvokeError(new ResponseMoveItemToStorageMessage()
                        {
                            message = UITextKeys.UI_ERROR_INTERNAL_SERVER_ERROR,
                        });
                        return;
                    }
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogError("Unable to move item to storage");
                Debug.LogException(ex);
                await MapNetworkManager.ReleaseReservedStorage(storageId, reservedStorageItems);
                RemoveStorageUser(userId, storageId, playerCharacterEntity);
                result.InvokeError(new ResponseMoveItemToStorageMessage()
                {
                    message = UITextKeys.UI_ERROR_INTERNAL_SERVER_ERROR,
                });
                return;
            }
            // Apply updated data
            playerCharacter.NonEquipItems = applyingPlayerCharacter.NonEquipItems;
            playerCharacter.EquipItems = applyingPlayerCharacter.EquipItems;
            playerCharacter.SelectableWeaponSets = applyingPlayerCharacter.SelectableWeaponSets;
            GameInstance.ServerStorageHandlers.SetStorageItems(storageId, storageItems);
            GameInstance.ServerStorageHandlers.NotifyStorageItemsUpdated(request.storageType, request.storageOwnerId);
            RemoveStorageUser(userId, storageId, playerCharacterEntity);
            result.InvokeSuccess(new ResponseMoveItemToStorageMessage());
#endif
        }

        public async UniTaskVoid HandleRequestSwapOrMergeStorageItem(RequestHandlerData requestHandler, RequestSwapOrMergeStorageItemMessage request, RequestProceedResultDelegate<ResponseSwapOrMergeStorageItemMessage> result)
        {
#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
            int fromIndex = request.fromIndex;
            int toIndex = request.toIndex;
            if (!GameInstance.ServerUserHandlers.TryGetPlayerCharacter(requestHandler.ConnectionId, out IPlayerCharacterData playerCharacter))
            {
                result.InvokeError(new ResponseSwapOrMergeStorageItemMessage()
                {
                    message = UITextKeys.UI_ERROR_NOT_LOGGED_IN,
                });
                return;
            }

            string userId = playerCharacter.UserId;
            StorageId storageId = new StorageId(request.storageType, request.storageOwnerId);

            if (!playerCharacter.CanAccessStorage(storageId))
            {
                result.InvokeError(new ResponseSwapOrMergeStorageItemMessage()
                {
                    message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                });
                return;
            }
            // Check that the character can move items or not
            BasePlayerCharacterEntity playerCharacterEntity = playerCharacter as BasePlayerCharacterEntity;
            if (playerCharacterEntity != null && !playerCharacterEntity.CanMoveItem())
            {
                result.InvokeError(new ResponseSwapOrMergeStorageItemMessage()
                {
                    message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                });
                return;
            }

            if (!AddStorageUser(userId, storageId))
            {
                result.InvokeError(new ResponseSwapOrMergeStorageItemMessage()
                {
                    message = UITextKeys.UI_ERROR_CANNOT_ACCESS_STORAGE,
                });
                return;
            }

            List<CharacterItem> storageItems;
            // What a guild's storage held when reading it reserved it for this request; null when nothing is reserved
            List<CharacterItem> reservedStorageItems = null;
            bool isLimitSlot;
            int slotLimit;
            try
            {
                // Get items from storage
                if (storageId.storageType == StorageType.Guild)
                {
                    if (!await MapNetworkManager.LoadStorageRoutine(storageId))
                    {
                        // Another request has the guild's storage, and kept it for as long as this one waited
                        RemoveStorageUser(userId, storageId);
                        result.InvokeError(new ResponseSwapOrMergeStorageItemMessage()
                        {
                            message = UITextKeys.UI_ERROR_OTHER_GUILD_MEMBER_ACCESSING_STORAGE,
                        });
                        return;
                    }
                    // Reading a guild's storage reserved it for this request: every way out from here gives it back
                    if (storageId.storageType == StorageType.Guild)
                        reservedStorageItems = new List<CharacterItem>(GameInstance.ServerStorageHandlers.GetStorageItems(storageId));
                }
                storageItems = GameInstance.ServerStorageHandlers.GetStorageItems(storageId);

                // Prepare storage data
                Storage storage = GameInstance.ServerStorageHandlers.GetStorage(storageId, out _);
                isLimitSlot = storage.slotLimit > 0;
                slotLimit = storage.slotLimit;
                if (!playerCharacter.SwapOrMergeStorageItem(storageId, isLimitSlot, slotLimit, storageItems, fromIndex, toIndex, out UITextKeys gameMessage))
                {
                    await MapNetworkManager.ReleaseReservedStorage(storageId, reservedStorageItems);
                    RemoveStorageUser(userId, storageId);
                    result.InvokeError(new ResponseSwapOrMergeStorageItemMessage()
                    {
                        message = gameMessage,
                    });
                    return;
                }
                if (GameInstance.ServerStorageHandlers.WillProceedStorageSaving(storageId.storageType, storageId.storageOwnerId))
                {
                    DatabaseApiResult updateResponse = await DatabaseClient.UpdateStorageItemsAsync(new UpdateStorageItemsReq()
                    {
                        StorageType = storageId.storageType,
                        StorageOwnerId = storageId.storageOwnerId,
                        StorageItems = storageItems,
                        DeleteStorageReservation = reservedStorageItems != null,
                    });
                    if (updateResponse.IsError)
                    {
                        await MapNetworkManager.ReleaseReservedStorage(storageId, reservedStorageItems);
                        RemoveStorageUser(userId, storageId);
                        result.InvokeError(new ResponseSwapOrMergeStorageItemMessage()
                        {
                            message = UITextKeys.UI_ERROR_INTERNAL_SERVER_ERROR,
                        });
                        return;
                    }
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogError("Unable to move item to storage");
                Debug.LogException(ex);
                await MapNetworkManager.ReleaseReservedStorage(storageId, reservedStorageItems);
                RemoveStorageUser(userId, storageId);
                result.InvokeError(new ResponseSwapOrMergeStorageItemMessage()
                {
                    message = UITextKeys.UI_ERROR_INTERNAL_SERVER_ERROR,
                });
                return;
            }
            GameInstance.ServerStorageHandlers.SetStorageItems(storageId, storageItems);
            GameInstance.ServerStorageHandlers.NotifyStorageItemsUpdated(request.storageType, request.storageOwnerId);
            RemoveStorageUser(userId, storageId);
            result.InvokeSuccess(new ResponseSwapOrMergeStorageItemMessage());
#endif
            return;
        }

#if (UNITY_EDITOR || UNITY_SERVER || !EXCLUDE_SERVER_CODES) && UNITY_STANDALONE
        private bool AddStorageUser(string userId, StorageId storageId)
        {
            if (!MapNetworkManager.storageUsers.TryGetValue(userId, out ConcurrentHashSet<StorageId> storageIds))
            {
                storageIds = MapNetworkManager.storageUsers.GetOrAdd(userId, _ => new ConcurrentHashSet<StorageId>());
            }
            return storageIds.Add(storageId);
        }

        private bool RemoveStorageUser(string userId, StorageId storageId, BasePlayerCharacterEntity entity = null)
        {
            if (entity != null)
                entity.IsUpdatingItems = false;
            if (!MapNetworkManager.storageUsers.TryGetValue(userId, out ConcurrentHashSet<StorageId> storageIds))
            {
                return false;
            }
            return storageIds.TryRemove(storageId);
        }

        private bool HasStorageUser(string userId, StorageId storageId)
        {
            return MapNetworkManager.storageUsers.TryGetValue(userId, out ConcurrentHashSet<StorageId> storageIds) && storageIds.Contains(storageId);
        }
#endif
    }
}
