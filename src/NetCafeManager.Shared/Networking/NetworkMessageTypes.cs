namespace NetCafeManager.Shared.Networking;

public static class NetworkMessageTypes
{
    public const string ProtocolHello = "PROTOCOL_HELLO";

    public const string MachineHandshakeBegin = "MACHINE_HANDSHAKE_BEGIN";
    public const string MachineHandshakeComplete = "MACHINE_HANDSHAKE_COMPLETE";
    public const string MachineHeartbeat = "MACHINE_HEARTBEAT";

    public const string MachineEnrollComplete = "MACHINE_ENROLL_COMPLETE";

    public const string SetupGetStatus = "SETUP_GET_STATUS";
    public const string SetupInitializeFirstAdmin = "SETUP_INITIALIZE_FIRST_ADMIN";

    public const string MachineRemoteCommandPoll =
    "MACHINE_REMOTE_COMMAND_POLL";
    public const string MachineRemoteCommandResult = "MACHINE_REMOTE_COMMAND_RESULT";

    public const string MachineProcessReport = "MACHINE_PROCESS_REPORT";
    public const string MachineUpdateCheck = "MACHINE_UPDATE_CHECK";
    public const string MachineUpdateDownload = "MACHINE_UPDATE_DOWNLOAD";
    public const string MachineUpdateReport = "MACHINE_UPDATE_REPORT";

    public const string AuthLogin = "AUTH_LOGIN";
    public const string AuthLoginSecondFactor = "AUTH_LOGIN_SECOND_FACTOR";
    public const string AuthLogout = "AUTH_LOGOUT";
    public const string AuthStepUp = "AUTH_STEP_UP";
    public const string AuthForgotPassword = "AUTH_FORGOT_PASSWORD";
    public const string AuthVerifyOtp = "AUTH_VERIFY_OTP";
    public const string AuthResetPassword = "AUTH_RESET_PASSWORD";

    public const string SessionStart = "SESSION_START";
    public const string SessionGetActive = "SESSION_GET_ACTIVE";
    public const string SessionEnd = "SESSION_END";

    public const string ProductPurchase = "PRODUCT_PURCHASE";
    public const string ProductList = "PRODUCT_LIST";

    public const string AdminTwoFactorStatus = "ADMIN_TWO_FACTOR_STATUS";
    public const string AdminTwoFactorBegin = "ADMIN_TWO_FACTOR_BEGIN";
    public const string AdminTwoFactorEnable = "ADMIN_TWO_FACTOR_ENABLE";
    public const string AdminTwoFactorDisable = "ADMIN_TWO_FACTOR_DISABLE";
    public const string AdminTwoFactorNewRecoveryCodes = "ADMIN_TWO_FACTOR_NEW_RECOVERY_CODES";

    public const string AdminCustomerList = "ADMIN_CUSTOMER_LIST";
    public const string AdminCustomerCreate = "ADMIN_CUSTOMER_CREATE";
    public const string AdminCustomerUpdate = "ADMIN_CUSTOMER_UPDATE";
    public const string AdminHourPackageList = "ADMIN_HOUR_PACKAGE_LIST";
    public const string AdminHourPackageSave = "ADMIN_HOUR_PACKAGE_SAVE";
    public const string AdminTopUp = "ADMIN_TOP_UP";
    public const string AdminTopUpHistory = "ADMIN_TOP_UP_HISTORY";
    public const string AdminInventoryList = "ADMIN_INVENTORY_LIST";
    public const string AdminInventorySave = "ADMIN_INVENTORY_SAVE";
    public const string AdminInventoryAdjust = "ADMIN_INVENTORY_ADJUST";
    public const string AdminInventoryDelete = "ADMIN_INVENTORY_DELETE";
    public const string AdminInvoiceList = "ADMIN_INVOICE_LIST";
    public const string AdminInvoiceSessionList = "ADMIN_INVOICE_SESSION_LIST";
    public const string AdminInvoiceCreate = "ADMIN_INVOICE_CREATE";
    public const string AdminInvoiceSetStatus = "ADMIN_INVOICE_SET_STATUS";
    public const string AdminRefundCreate = "ADMIN_REFUND_CREATE";
    public const string AdminRefundHistory = "ADMIN_REFUND_HISTORY";
    public const string AdminMachineList = "ADMIN_MACHINE_LIST";
    public const string AdminMachineSetStatus = "ADMIN_MACHINE_SET_STATUS";
    public const string AdminMachineHistoryList = "ADMIN_MACHINE_HISTORY_LIST";
    public const string AdminMachineCreateEnrollment = "ADMIN_MACHINE_CREATE_ENROLLMENT";
    public const string AdminMachineRevokeKey = "ADMIN_MACHINE_REVOKE_KEY";
    public const string AdminRemoteCommandQueue = "ADMIN_REMOTE_COMMAND_QUEUE";
    public const string AdminRemoteCommandHistory = "ADMIN_REMOTE_COMMAND_HISTORY";
    public const string AdminWakeOnLan = "ADMIN_WAKE_ON_LAN";
    public const string AdminHostLanInfo = "ADMIN_HOST_LAN_INFO";
    public const string AdminProcessSnapshotList = "ADMIN_PROCESS_SNAPSHOT_LIST";
    public const string AdminBlockPolicyList = "ADMIN_BLOCK_POLICY_LIST";
    public const string AdminBlockPolicySave = "ADMIN_BLOCK_POLICY_SAVE";
    public const string AdminBlockPolicyToggle = "ADMIN_BLOCK_POLICY_TOGGLE";
    public const string AdminViolationList = "ADMIN_VIOLATION_LIST";
    public const string AdminStatisticsOverview = "ADMIN_STATISTICS_OVERVIEW";
    public const string AdminAuditList = "ADMIN_AUDIT_LIST";
    public const string AdminCloudSyncStatus = "ADMIN_CLOUD_SYNC_STATUS";
    public const string AdminHealthGet = "ADMIN_HEALTH_GET";
    public const string AdminBackupNow = "ADMIN_BACKUP_NOW";
    public const string AdminUpdateOverview = "ADMIN_UPDATE_OVERVIEW";
    public const string AdminUpdateStart = "ADMIN_UPDATE_START";
    public const string AdminUpdateCancel = "ADMIN_UPDATE_CANCEL";

    public const string CommandResult = "COMMAND_RESULT";
    public const string Error = "ERROR";
}
