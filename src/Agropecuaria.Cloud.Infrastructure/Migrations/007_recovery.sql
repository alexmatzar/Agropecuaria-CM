ALTER TABLE cloud_devices ADD COLUMN recovery_id UUID;
ALTER TABLE cloud_devices ADD COLUMN recovery_source UUID;
ALTER TABLE cloud_devices ADD COLUMN recovery_checkpoint TEXT;
CREATE UNIQUE INDEX ux_cloud_recovery ON cloud_devices(tenant_id,store_id,recovery_id) WHERE recovery_id IS NOT NULL;
