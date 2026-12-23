# Plano de Trabalho — Evolução do Chronoline

Este documento registra as oportunidades identificadas na análise do repositório organizadas em **5 trilhas priorizadas** (do maior retorno imediato / redução de risco até evoluções estruturais de produção).

- **Trilhas 1, 2, 3, 4 e 5 (5.1–5.4 + retenção)**: concluídas.
- **Roadmap futuro de produto**: novos brokers (Kafka/SQS/Service Bus) e templates/transformação de payload por destino.

---

## Matriz Resumo de Priorização

| Trilha | Foco | Impacto | Esforço | Status |
| --- | --- | --- | --- | --- |
| **1. Confiabilidade & Bugs Sutis** | Corrigir race conditions, bugs de concorrência no Blazor/EF e vazamento de conexão RabbitMQ | Alto | Baixo | **Concluída** |
| **2. Banco de Dados & Migrations** | EF Core Migrations por módulo + índices faltantes para o dashboard de Ops | Alto | Médio | **Concluída** |
| **3. Segurança & Proteção de Dados** | Proteção de segredos (`AuthHeaderValue`), API Keys na ingestão, OIDC no Admin e proteção SSRF | Alto | Médio–Alto | **Concluída** |
| **4. Qualidade & Cobertura de Testes** | Testes unitários completos, testes HTTP (`WebApplicationFactory`) e integração com PostgreSQL 17 real (Testcontainers) | Alto | Médio | **Concluída** *(108 testes passando)* |
| **5. UX Admin, Operação & Retenção** | Formulário isolado de destinos, UI 100% em inglês, edição/`Pause`/`Resume`, health checks reais, métricas e retenção configurável | Médio | Médio | **Concluída** |

---

## Trilha 1 — Confiabilidade e Bugs Sutis ✅

- [x] **1.1 Race condition na `Idempotency-Key`** — Tratamento de violação de índice único (`23505`) em [`IngestionService.cs`](../src/Chronoline.Modules.Ingestion/IngestionService.cs), limpando `ChangeTracker` e retornando o evento vencedor, além de `Trim()` consistente da chave.
- [x] **1.2 Concorrência no `DbContext` da página de Operações (`Ops.razor`)** — Substituição de `Timer` por `PeriodicTimer` + `CancellationTokenSource` + `IAsyncDisposable` + `SemaphoreSlim` em [`Ops.razor`](../src/Chronoline.Host/Components/Pages/Ops.razor) (e preservação da mensagem de corrida em `ActAsync`).
- [x] **1.3 Descarte seguro de conexão/canal na reconexão do RabbitMQ** — Reaproveitamento de `_connection` aberta, `SafeDisposeAsync` de canal/conexão antigos e sincronização de publicação em [`RabbitMqMessageBroker.cs`](../src/Chronoline.Modules.Dispatch/RabbitMqMessageBroker.cs).
- [x] **1.4 Página `/Error` e paralelismo limitado no `OutboxWorker`** — Adicionada [`Error.razor`](../src/Chronoline.Host/Components/Pages/Error.razor) e `Dispatch:MaxDegreeOfParallelism` (padrão `4`) com `AsyncServiceScope` isolado por item em [`OutboxWorker.cs`](../src/Chronoline.Modules.Dispatch/OutboxWorker.cs).

---

## Trilha 2 — Banco de Dados: Migrations e Índices de Performance ✅

- [x] **2.1 Substituir criação manual de schema por EF Core Migrations** — Configurado `__EFMigrationsHistory` por schema (`configuration`, `ingestion`, `dispatch`), geradas migrations `InitialCreate` para os 3 módulos e substituído o bootstrap manual em [`Program.cs`](../src/Chronoline.Host/Program.cs) por `Database.MigrateAsync()` protegido por `!EF.IsDesignTime` e `Database:AutoMigrate`.
- [x] **2.2 Índices voltados às consultas de Ops e DLQ** — Adicionados índices `(Status, CompletedAt)` e `(Status, CreatedAt)` em `ingestion."Outbox"` e índice parcial `StartedAt DESC WHERE "Success" = false` em `dispatch."Attempts"`.

---

## Trilha 3 — Segurança e Proteção de Dados ✅

- [x] **3.1 Proteção de segredos de callback (`AuthHeaderValue`)** — Criptografia em repouso via ASP.NET Core Data Protection ([`DataProtectionSecretProtector.cs`](../src/Chronoline.Host/Security/DataProtectionSecretProtector.cs)) em `configuration."Destinations"`, remoção do segredo em texto claro do `DestinationSnapshot` da outbox e resolução sob demanda por `DestinationId` via `IDestinationSecretProvider` no [`CallbackExecutor.cs`](../src/Chronoline.Modules.Dispatch/CallbackExecutor.cs).
- [x] **3.2 API Keys persistidas com hash SHA-256 e escopos** — Tabela `configuration."ApiKeys"` (migration `AddApiKeys`), [`ApiKeyService.cs`](../src/Chronoline.Modules.Configuration/ApiKeyService.cs) com escopos (`events:write`, `timeline:read`, `admin`), seed idempotente via `Security:BootstrapApiKey`, [`ApiKeyAuthenticationHandler.cs`](../src/Chronoline.Host/Security/ApiKeyAuthenticationHandler.cs), endpoints `/api/configuration/api-keys*` e tela [`ApiKeys.razor`](../src/Chronoline.Host/Components/Pages/ApiKeys.razor).
- [x] **3.3 Autenticação OIDC para o Blazor Admin** — Integração `Microsoft.AspNetCore.Authentication.OpenIdConnect` + Cookie Auth em [`SecurityExtensions.cs`](../src/Chronoline.Host/Security/SecurityExtensions.cs) (PKCE, suporte a `RequiredRole` e `realm_access.roles` do Keycloak, `/auth/login` e `/auth/logout`, `AuthorizeRouteView` + [`RedirectToLogin.razor`](../src/Chronoline.Host/Components/RedirectToLogin.razor)), fail-closed por padrão em produção e modo dev em `appsettings.Development.json`.
- [x] **3.4 Proteção contra SSRF nos callbacks HTTP** — [`CallbackUrlGuard.cs`](../src/Chronoline.SharedKernel/CallbackUrlGuard.cs) + `SocketsHttpHandler.ConnectCallback` com bloqueio de IPs privados/loopback/link-local/CGNAT/ULA/IPv4-mapped/NAT64 e `AllowAutoRedirect = false`, controlado por `Dispatch:AllowPrivateCallbackAddresses` (`false` em produção).

---

## Trilha 4 — Qualidade e Cobertura de Testes ✅

- [x] **4.1 Suítes unitárias e HTTP completas (`tests/Chronoline.Tests`)** — Adicionadas [`ConfigurationServiceTests.cs`](../tests/Chronoline.Tests/ConfigurationServiceTests.cs), [`CallbackExecutorTests.cs`](../tests/Chronoline.Tests/CallbackExecutorTests.cs), [`OpsAndTimelineServiceTests.cs`](../tests/Chronoline.Tests/OpsAndTimelineServiceTests.cs), [`RetentionCleanupWorkerTests.cs`](../tests/Chronoline.Tests/RetentionCleanupWorkerTests.cs), [`ApiEndpointsTests.cs`](../tests/Chronoline.Tests/ApiEndpointsTests.cs) (`WebApplicationFactory<Program>`) e expansão de [`OutboxWorkerTests.cs`](../tests/Chronoline.Tests/OutboxWorkerTests.cs) (104 testes).
- [x] **4.2 Testes de integração com PostgreSQL 17 real (`tests/Chronoline.IntegrationTests`)** — Projeto dedicado com Testcontainers validando migrations por schema, índices Ops/DLQ, claim multi-instância com `FOR UPDATE SKIP LOCKED`, race condition real de `Idempotency-Key` (`23505`), `ExecuteUpdateAsync` (DLQ/API keys) e `ExecuteDeleteAsync` (retenção) (4 testes).

---

## Trilha 5 — UX Admin, Operação e Evoluções Funcionais ✅

- [x] **5.1 Formulário isolado de destinos** — Extraído [`DestinationForm.razor`](../src/Chronoline.Host/Components/DestinationForm.razor) com estado isolado por card/destino, suportando criação e edição completas (`HttpMethod`, headers customizados, `InitialRetryDelaySeconds` e rotação/remoção de `AuthHeaderValue`).
- [x] **5.2 Padronização de idioma da UI (Inglês)** — Toda a interface administrativa ([`MainLayout.razor`](../src/Chronoline.Host/Components/Layout/MainLayout.razor), [`Ops.razor`](../src/Chronoline.Host/Components/Pages/Ops.razor) e demais páginas) unificada em inglês.
- [x] **5.3 Gestão completa de Configuração (`IsActive` e Edição)** — Adicionados `PATCH /api/configuration/event-types/{id}` e `PATCH /api/configuration/destinations/{id}` em [`ConfigurationService.cs`](../src/Chronoline.Modules.Configuration/ConfigurationService.cs) e botões `Pause`/`Resume` + `Edit` em [`EventTypes.razor`](../src/Chronoline.Host/Components/Pages/EventTypes.razor).
- [x] **5.4 Observabilidade e Health Checks reais** — Adicionados `/health/live` e `/health/ready` (PostgreSQL + RabbitMQ em JSON, 503 quando indisponível) em [`HealthCheckExtensions.cs`](../src/Chronoline.Host/Health/HealthCheckExtensions.cs) e métricas `System.Diagnostics.Metrics` (`Meter("Chronoline")`) em [`ChronolineMetrics.cs`](../src/Chronoline.SharedKernel/ChronolineMetrics.cs).
- [x] **5.5 Política de retenção / limpeza configurável** — Adicionados `IOutboxRetentionStore` e [`RetentionCleanupWorker.cs`](../src/Chronoline.Modules.Dispatch/RetentionCleanupWorker.cs) (opt-in via `Retention:Enabled`) com deleção em lotes limitados de `Outbox` concluída/descartada e `Attempts` antigos, preservando timeline e DLQ ativa.

---

## Roadmap futuro de produto (próximos passos opcionais)

- **Novos brokers** atrás de `IMessageBroker` (Kafka, Amazon SQS, Azure Service Bus).
- **Transformação/templates de payload** por destino (ex.: Scriban/Liquid ou envelope padrão com metadados do evento).
