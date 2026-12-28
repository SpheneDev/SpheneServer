using Sphene.API.Data;
using Sphene.API.Data.Enum;
using Sphene.API.Dto;
using Sphene.API.Dto.Announcement;
using Sphene.API.Dto.CharaData;
using Sphene.API.Dto.Group;
using Sphene.API.Dto.User;
using Sphene.API.Dto.Files;
using Sphene.API.Dto.Visibility;

namespace SpheneServer.Hubs
{
    public partial class SpheneHub
    {
        public Task Client_DownloadReady(Guid requestId) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_GroupChangePermissions(GroupPermissionDto groupPermission) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_GroupDelete(GroupDto groupDto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_GroupPairChangeUserInfo(GroupPairUserInfoDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_GroupPairJoined(GroupPairFullInfoDto groupPairInfoDto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_GroupPairLeft(GroupPairDto groupPairDto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_GroupSendFullInfo(GroupFullInfoDto groupInfo) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_GroupSendInfo(GroupInfoDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserReceiveBypassEmote(BypassEmoteUpdateDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserReceiveEmoteState(EmoteStateUpdateDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_ReceiveServerMessage(MessageSeverity messageSeverity, string message) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UpdateSystemInfo(SystemInfoDto systemInfo) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserAddClientPair(UserPairDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserReceiveCharacterData(OnlineUserCharaDataDto dataDto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserReceiveUploadStatus(UserUploadStatusDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserRemoveClientPair(UserDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserSendOffline(UserDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserSendOnline(OnlineUserIdentDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserUpdateOtherPairPermissions(UserPermissionsDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserUpdateProfile(UserDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserUpdateSelfPairPermissions(UserPermissionsDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserUpdateDefaultPermissions(DefaultPermissionsDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserReceiveCharacterDataAcknowledgment(CharacterDataAcknowledgmentDto acknowledgmentDto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserReceiveCharacterDataAcknowledgmentV2(CharacterDataAcknowledgmentEventDto acknowledgmentEventDto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UpdateUserIndividualPairStatusDto(UserIndividualPairStatusDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_GroupChangeUserPairPermissions(GroupPairUserPermissionDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_GposeLobbyJoin(UserData userData) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_GposeLobbyLeave(UserData userData) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_GposeLobbyPushCharacterData(CharaDataDownloadDto charaDownloadDto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_GposeLobbyPushPoseData(UserData userData, PoseData poseData) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_GposeLobbyPushWorldData(UserData userData, WorldData worldData) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_AreaBoundJoinRequest(AreaBoundJoinRequestDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_AreaBoundJoinResponse(AreaBoundJoinResponseDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_AreaBoundSyncshellBroadcast(AreaBoundBroadcastDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_AreaBoundSyncshellConfigurationUpdate() => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserMutualVisibilityUpdate(MutualVisibilityDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserGposeStateUpdate(UserGposeStateDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserReceiveFileNotification(FileTransferNotificationDto notification) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserPenumbraReceivePreferenceUpdate(UserPenumbraReceivePreferenceDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserSupporterStyleUpdate(UserSupporterStyleDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserCharacterDataRefreshRequested(UserData requester) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserUpdateSupporterStatus(bool isSupporter) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserIdentityUpdated(UserDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_AnnouncementPublished(AnnouncementDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_AdminSupportReportCreated(Sphene.API.Dto.Support.SupportReportSummaryDto dto)
        => throw new PlatformNotSupportedException();
        public Task Client_AdminSupportReportDeleted(Sphene.API.Dto.Support.SupportReportDeletedDto dto)
        => throw new PlatformNotSupportedException();
        public Task Client_AdminContentReportCreated(Sphene.API.Dto.Group.CommunityReportDto dto)
        => throw new PlatformNotSupportedException();
        public Task Client_ReportMessageAdded(Sphene.API.Dto.Group.ReportThreadMessageDto message)
        => throw new PlatformNotSupportedException();
        public Task Client_AdminReportMessageAdded(Sphene.API.Dto.Group.ReportThreadMessageDto message)
        => throw new PlatformNotSupportedException();

    public Task Client_AnnouncementsChanged() => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_CommunityChanged(CommunityChangedDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");

        public Task Client_UserReactionChanged(UserReactionChangedDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
        public Task Client_UserNotification(UserNotificationDto dto) => throw new PlatformNotSupportedException("Calling clientside method on server not supported");
    }
}
