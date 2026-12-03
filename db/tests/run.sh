#!/bin/bash
# Applies the scripts to throwaway databases and runs the SQL tests. Drops the databases at the end.
# Needs a superuser connection, for example:
#   docker compose up -d
#   PGHOST=localhost PGUSER=postgres PGPASSWORD=postgres db/tests/run.sh
# Run it in the pipeline: it fails (exit code != 0) on the first broken check.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
psql=(psql -v ON_ERROR_STOP=1 --quiet)
suffix="$$"
catalog="test_catalog_$suffix"
catalog2="test_catalog2_$suffix"
business="test_business_$suffix"

cleanup() {
    "${psql[@]}" --dbname postgres -c "drop database if exists $catalog" -c "drop database if exists $catalog2" -c "drop database if exists $business" >/dev/null 2>&1 || true
}
trap cleanup EXIT

"${psql[@]}" --dbname postgres -c "create database $catalog" -c "create database $catalog2" -c "create database $business"

for f in "$here"/catalog/*.sql;  do "${psql[@]}" --dbname "$catalog"  --output /dev/null -f "$f"; "${psql[@]}" --dbname "$catalog2" --output /dev/null -f "$f"; done
for f in "$here"/business/*.sql; do "${psql[@]}" --dbname "$business" --output /dev/null -f "$f"; done

"${psql[@]}" --dbname "$catalog"  -f "$here/tests/catalog_ranges.sql"
"${psql[@]}" --dbname "$catalog2" -f "$here/tests/catalog_allocation.sql"
"${psql[@]}" --dbname "$business" -f "$here/tests/business_security.sql"
"${psql[@]}" --dbname "$business" -f "$here/tests/business_id_pool.sql"
echo "All SQL tests passed."
