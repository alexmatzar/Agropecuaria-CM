CREATE TABLE cloud_product_images (
    tenant_id TEXT NOT NULL, store_id TEXT NOT NULL, product_id UUID NOT NULL,
    hash TEXT NOT NULL CHECK(hash ~ '^[0-9A-F]{64}$'), event_id UUID NOT NULL,
    PRIMARY KEY(tenant_id,store_id,product_id),
    FOREIGN KEY(tenant_id,store_id,product_id) REFERENCES cloud_products(tenant_id,store_id,id),
    FOREIGN KEY(tenant_id,store_id,event_id) REFERENCES cloud_events(tenant_id,store_id,event_id)
);
CREATE INDEX ix_cloud_product_image_hash ON cloud_product_images(tenant_id,store_id,hash);
