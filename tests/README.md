# Integration Tests — User Secrets Setup

The integration tests start an Elasticsearch themselves (`Elastic.Elasticsearch.Ephemeral`). To run them against a cluster you already have, set
the cluster in the
[dotnet user secrets](https://learn.microsoft.com/en-us/aspnet/core/security/app-secrets)
store (`UserSecretsId: elastic-ingest-dotnet-tests`), defined in
`tests/Directory.Build.props`.

## Setting Secrets

Run these commands from `tests/Elastic.Ingest.Elasticsearch.IntegrationTests`:

```bash
dotnet user-secrets set "Parameters:ElasticsearchUrl" "https://localhost:9200"
dotnet user-secrets set "Parameters:ElasticsearchApiKey" "<base64-api-key>"
```

## Listing & Clearing Secrets

```bash
# List all secrets (run from a test project directory)
dotnet user-secrets list

# Remove a single secret
dotnet user-secrets remove "Parameters:ElasticsearchApiKey"

# Clear all secrets
dotnet user-secrets clear
```

## Running Tests

```bash
dotnet test --project tests/Elastic.Ingest.Elasticsearch.IntegrationTests
```
