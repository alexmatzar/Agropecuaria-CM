CREATE TABLE cloud_inventory_documents (
    tenant_id TEXT NOT NULL, store_id TEXT NOT NULL, operation_id UUID NOT NULL,
    operator_id TEXT NOT NULL, supplier_key TEXT, reference_key TEXT, document_json JSONB NOT NULL,
    PRIMARY KEY (tenant_id,store_id,operation_id),
    UNIQUE (tenant_id,store_id,supplier_key,reference_key),
    FOREIGN KEY (tenant_id,store_id,operation_id) REFERENCES cloud_events(tenant_id,store_id,event_id),
    FOREIGN KEY (tenant_id,store_id,operator_id) REFERENCES cloud_memberships(tenant_id,store_id,operator_id));
