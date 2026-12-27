-- Supabase (PostgreSQL) schema & Row Level Security for NetCafeManager remote status view.
-- SQL Server at the cafe remains the authoritative operational database.
-- Only the on-premise NetCafeManager.Server (service_role) writes via the version-guarded RPC.

CREATE TABLE IF NOT EXISTS public.netcafe_machine_status
(
    computer_id INTEGER PRIMARY KEY,
    computer_name TEXT NOT NULL,
    status TEXT NOT NULL,
    connection_status TEXT NOT NULL,
    status_version BIGINT NOT NULL CHECK (status_version >= 0),
    last_event_id UUID NOT NULL,
    ip_address TEXT NULL,
    last_heartbeat_at_utc TIMESTAMPTZ NULL,
    maintenance_reason TEXT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL,
    synced_at_utc TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS public.netcafe_cloud_viewers
(
    user_id UUID PRIMARY KEY REFERENCES auth.users (id) ON DELETE CASCADE,
    granted_at_utc TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

ALTER TABLE public.netcafe_machine_status ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.netcafe_cloud_viewers ENABLE ROW LEVEL SECURITY;

-- Authorized remote administrators can ONLY read machine status snapshots.
DROP POLICY IF EXISTS "allow_authorized_viewers_select_machine_status" ON public.netcafe_machine_status;
CREATE POLICY "allow_authorized_viewers_select_machine_status"
    ON public.netcafe_machine_status
    FOR SELECT
    TO authenticated
    USING (EXISTS (
        SELECT 1
        FROM public.netcafe_cloud_viewers v
        WHERE v.user_id = auth.uid()
    ));

-- Version-guarded idempotent upsert called by SupabasePostgrestMachineSyncClient.
-- Returns TRUE when inserted/updated, FALSE when ignored because cloud already holds a newer status_version.
CREATE OR REPLACE FUNCTION public.upsert_netcafe_machine_status(
    p_event_id UUID,
    p_computer_id INTEGER,
    p_computer_name TEXT,
    p_status TEXT,
    p_connection_status TEXT,
    p_status_version BIGINT,
    p_ip_address TEXT,
    p_last_heartbeat_at_utc TIMESTAMPTZ,
    p_maintenance_reason TEXT,
    p_updated_at_utc TIMESTAMPTZ
)
RETURNS BOOLEAN
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = public
AS $$
DECLARE
    v_rows INTEGER;
BEGIN
    INSERT INTO public.netcafe_machine_status
    (
        computer_id,
        computer_name,
        status,
        connection_status,
        status_version,
        last_event_id,
        ip_address,
        last_heartbeat_at_utc,
        maintenance_reason,
        updated_at_utc,
        synced_at_utc
    )
    VALUES
    (
        p_computer_id,
        p_computer_name,
        p_status,
        p_connection_status,
        p_status_version,
        p_event_id,
        p_ip_address,
        p_last_heartbeat_at_utc,
        p_maintenance_reason,
        p_updated_at_utc,
        NOW()
    )
    ON CONFLICT (computer_id) DO UPDATE
    SET
        computer_name = EXCLUDED.computer_name,
        status = EXCLUDED.status,
        connection_status = EXCLUDED.connection_status,
        status_version = EXCLUDED.status_version,
        last_event_id = EXCLUDED.last_event_id,
        ip_address = EXCLUDED.ip_address,
        last_heartbeat_at_utc = EXCLUDED.last_heartbeat_at_utc,
        maintenance_reason = EXCLUDED.maintenance_reason,
        updated_at_utc = EXCLUDED.updated_at_utc,
        synced_at_utc = NOW()
    WHERE EXCLUDED.status_version > public.netcafe_machine_status.status_version
       OR (EXCLUDED.status_version = public.netcafe_machine_status.status_version
           AND public.netcafe_machine_status.last_event_id = EXCLUDED.last_event_id);

    GET DIAGNOSTICS v_rows = ROW_COUNT;
    RETURN v_rows > 0;
END;
$$;

REVOKE ALL ON FUNCTION public.upsert_netcafe_machine_status(
    UUID, INTEGER, TEXT, TEXT, TEXT, BIGINT, TEXT, TIMESTAMPTZ, TEXT, TIMESTAMPTZ
) FROM PUBLIC, anon, authenticated;
GRANT EXECUTE ON FUNCTION public.upsert_netcafe_machine_status(
    UUID, INTEGER, TEXT, TEXT, TEXT, BIGINT, TEXT, TIMESTAMPTZ, TEXT, TIMESTAMPTZ
) TO service_role;
