# FileVault db-init: creates/updates the schema and the API's database login, then exits.
# Build context is this directory (Backend/.dockerignore keeps Docker/ out of the API image):
#   docker build -t filevault-db-init ./Backend/Docker/db
# Holds only the SQL scripts and db-init.sh; the passwords come from the environment at run time.
FROM mcr.microsoft.com/mssql/server:2022-latest@sha256:4402d880dd4c34bfa7d8705e56a86cd6c88da80a1f6bbbe741f999e76264a090
COPY init.sql app-login.sql /db/
COPY --chmod=755 db-init.sh /usr/local/bin/db-init.sh
ENTRYPOINT ["/usr/local/bin/db-init.sh"]
