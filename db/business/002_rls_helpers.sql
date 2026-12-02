-- Business database · row-level security helpers
-- Applied to every business database, after the schema scripts.

-- Applies tenant isolation to every base table in the given schema that has a tenant_id column.
-- Idempotent: safe to run after every migration. Global tables (no tenant_id) are left alone.
-- p_tables: optional list to roll out by groups; null = every table with tenant_id.
create or replace function sec.apply_tenant_isolation(p_schema text default 'public', p_tables text[] default null)
returns table (table_name text, applied boolean)
language plpgsql as $$
declare t record;
begin
    for t in
        select c.table_name as name
        from information_schema.columns c
        join information_schema.tables x
          on x.table_schema = c.table_schema and x.table_name = c.table_name
        where c.table_schema = p_schema
          and c.column_name = 'tenant_id'
          and x.table_type = 'BASE TABLE'
          and (p_tables is null or c.table_name = any (p_tables))
        order by c.table_name
    loop
        execute format('alter table %I.%I enable row level security', p_schema, t.name);
        execute format('alter table %I.%I force row level security', p_schema, t.name);
        execute format('drop policy if exists tenant_isolation on %I.%I', p_schema, t.name);
        execute format(
            'create policy tenant_isolation on %I.%I using (tenant_id = sec.current_tenant()) with check (tenant_id = sec.current_tenant())',
            p_schema, t.name);
        table_name := t.name;
        applied := true;
        return next;
    end loop;
end $$;

-- Coverage report: every base table and whether it is protected.
-- A business table must have tenant_id, RLS enabled, RLS forced and the tenant_isolation policy.
create or replace view sec.rls_coverage as
select
    c.relname                                                     as table_name,
    exists (select 1 from information_schema.columns col
            where col.table_schema = n.nspname and col.table_name = c.relname
              and col.column_name = 'tenant_id')                  as has_tenant_id,
    c.relrowsecurity                                              as rls_enabled,
    c.relforcerowsecurity                                         as rls_forced,
    exists (select 1 from pg_policies p
            where p.schemaname = n.nspname and p.tablename = c.relname
              and p.policyname = 'tenant_isolation')              as has_policy
from pg_class c
join pg_namespace n on n.oid = c.relnamespace
where n.nspname = 'public' and c.relkind = 'r';

-- Tables that have tenant_id but are NOT fully protected. Must return no rows.
create or replace view sec.rls_gaps as
select table_name
from sec.rls_coverage
where has_tenant_id and not (rls_enabled and rls_forced and has_policy);
