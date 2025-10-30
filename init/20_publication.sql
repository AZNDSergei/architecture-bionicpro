ALTER ROLE crm_user WITH REPLICATION;

DROP PUBLICATION IF EXISTS crm_pub;
CREATE PUBLICATION crm_pub FOR TABLE
  public.customers,
  public.orders
  WITH (publish = 'insert,update,delete');
