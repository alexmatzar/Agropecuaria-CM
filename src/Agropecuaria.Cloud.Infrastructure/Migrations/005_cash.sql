-- Only writers already enrolled before the upgrade may drain old v5 sales before opening a drawer.
ALTER TABLE cloud_devices ADD COLUMN legacy_sales BOOLEAN NOT NULL DEFAULT false;
UPDATE cloud_devices SET legacy_sales=true WHERE active AND can_write;

CREATE TABLE cloud_cash_shifts (
    tenant_id TEXT NOT NULL, store_id TEXT NOT NULL, id UUID NOT NULL, cashier_id UUID NOT NULL,
    revision BIGINT NOT NULL CHECK(revision>0), closed BOOLEAN NOT NULL,
    PRIMARY KEY(tenant_id,store_id,id),
    FOREIGN KEY(tenant_id,store_id,id) REFERENCES cloud_events(tenant_id,store_id,event_id));
CREATE UNIQUE INDEX ux_cloud_cash_open ON cloud_cash_shifts(tenant_id,store_id) WHERE NOT closed;
CREATE INDEX ix_cloud_cash_owner ON cloud_cash_shifts(tenant_id,store_id,cashier_id);

CREATE TABLE cloud_cash_entries (
    tenant_id TEXT NOT NULL, store_id TEXT NOT NULL, shift_id UUID NOT NULL, revision BIGINT NOT NULL CHECK(revision>0),
    operation_id UUID NOT NULL, operator_id UUID NOT NULL, kind TEXT NOT NULL, sale_id UUID,
    change_minor BIGINT CHECK(change_minor>=0), card_ref TEXT, transfer_ref TEXT, entry_json JSONB NOT NULL,
    PRIMARY KEY(tenant_id,store_id,shift_id,revision),
    UNIQUE(tenant_id,store_id,operation_id), UNIQUE(tenant_id,store_id,sale_id),
    UNIQUE(tenant_id,store_id,card_ref), UNIQUE(tenant_id,store_id,transfer_ref),
    CHECK((kind='SalePaid')=(sale_id IS NOT NULL)), CHECK((sale_id IS NULL)=(change_minor IS NULL)),
    FOREIGN KEY(tenant_id,store_id,shift_id) REFERENCES cloud_cash_shifts(tenant_id,store_id,id),
    FOREIGN KEY(tenant_id,store_id,sale_id) REFERENCES cloud_sales(tenant_id,store_id,id),
    FOREIGN KEY(tenant_id,store_id,operation_id) REFERENCES cloud_events(tenant_id,store_id,event_id));
