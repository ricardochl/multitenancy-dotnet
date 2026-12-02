#!/bin/bash
# Creates the sample databases and applies the scripts. The PostgreSQL container
# runs it on first start (docker-entrypoint-initdb.d).
set -euo pipefail
psql=(psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --quiet --output /dev/null)

for db in catalog business_shared business_dedicated_7001 business_tier3 business_customer_hosted; do
    "${psql[@]}" --dbname postgres -c "create database $db"
done

# Catalog: tenants, databases and feature flags
for f in /scripts/catalog/*.sql; do "${psql[@]}" --dbname catalog -f "$f"; done
"${psql[@]}" --dbname catalog -f /scripts/sample/catalog_data.sql

# Business databases: the SAME schema in all of them
for db in business_shared business_dedicated_7001 business_tier3 business_customer_hosted; do
    for f in /scripts/business/*.sql; do "${psql[@]}" --dbname "$db" -f "$f"; done
done
"${psql[@]}" --dbname business_shared          -f /scripts/sample/business_shared_data.sql
"${psql[@]}" --dbname business_dedicated_7001  -f /scripts/sample/business_dedicated_data.sql
"${psql[@]}" --dbname business_tier3           -f /scripts/sample/business_tier3_data.sql
"${psql[@]}" --dbname business_customer_hosted -f /scripts/sample/business_customer_hosted_data.sql
