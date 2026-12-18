ALTER TABLE cloud_memberships ADD COLUMN max_discount_bps INTEGER NOT NULL DEFAULT 0
    CHECK(max_discount_bps BETWEEN 0 AND 10000 AND (max_discount_bps=0 OR (role='Cashier' AND active=1)));
ALTER TABLE cloud_sales ADD COLUMN discount_minor BIGINT NOT NULL DEFAULT 0 CHECK(discount_minor>=0);
ALTER TABLE cloud_sales ADD COLUMN discount_json TEXT;

CREATE TABLE cloud_sale_adjustments (
    tenant_id TEXT NOT NULL, store_id TEXT NOT NULL, operation_id UUID NOT NULL, sale_id UUID NOT NULL,
    sequence BIGINT GENERATED ALWAYS AS IDENTITY, document_json JSONB NOT NULL,
    PRIMARY KEY(tenant_id,store_id,operation_id),
    FOREIGN KEY(tenant_id,store_id,operation_id) REFERENCES cloud_cash_entries(tenant_id,store_id,operation_id),
    FOREIGN KEY(tenant_id,store_id,sale_id) REFERENCES cloud_sales(tenant_id,store_id,id));
CREATE INDEX ix_cloud_adjustments_sale ON cloud_sale_adjustments(tenant_id,store_id,sale_id,sequence);
