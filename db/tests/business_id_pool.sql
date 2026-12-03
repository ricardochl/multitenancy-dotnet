-- Tests of the tenant ID pool. Run on a business database with db/business/*.sql applied.
\set ON_ERROR_STOP on

do $$
declare a bigint; b bigint; c bigint;
begin
    if sec.add_tenant_ids(array[10003, 10001, 10002, 10002]) <> 3 then
        raise exception 'FAILED: add_tenant_ids did not count 3 new IDs';
    end if;
    if sec.add_tenant_ids(array[10001, 10004]) <> 1 then
        raise exception 'FAILED: an ID already in the pool was added again';
    end if;
    if sec.tenant_id_pool_remaining() <> 4 then
        raise exception 'FAILED: remaining should be 4';
    end if;

    a := sec.take_tenant_id(); b := sec.take_tenant_id(); c := sec.take_tenant_id();
    if (a, b, c) <> (10001, 10002, 10003) then
        raise exception 'FAILED: IDs were not handed out in order: %, %, %', a, b, c;
    end if;
    if sec.tenant_id_pool_remaining() <> 1 then
        raise exception 'FAILED: remaining should be 1';
    end if;

    perform sec.take_tenant_id();
    begin
        perform sec.take_tenant_id();
        raise exception 'FAILED: an empty pool did not fail';
    exception when sqlstate 'YT001' then
        null; -- expected
    end;
end $$;

\echo business_id_pool: OK
