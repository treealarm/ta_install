# The deployment PostgreSQL image: PostGIS for VmsMap and pgvector for VmsAnalyticsSingleton in one
# server. Built and published by scripts/build-images.sh / scripts/push-images.sh as
# treealarm/postgres.
#
# Unlike the dev stack, which follows `latest` (CLAUDE.md, "Docker image versions"), the deployment
# pins what it runs: PostgreSQL 18 (the major the Windows installer pins too) and PostGIS 3.7
# through the base tag, and the exact pgvector package build for Debian trixie, which that base
# image is. A new pgvector is a deliberate change to the line below, not a side effect of a rebuild.
FROM postgis/postgis:18-3.7

RUN apt-get update \
 && apt-get install -y --no-install-recommends postgresql-18-pgvector=1.0.0-1.pgdg13+1 \
 && rm -rf /var/lib/apt/lists/*
