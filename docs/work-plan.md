# Plano de Trabalho — Evolução do Chronoline

Este documento registra as oportunidades identificadas na análise do repositório organizadas em **5 trilhas priorizadas** (do maior retorno imediato / redução de risco até evoluções estruturais de produção).

- **Trilhas 1, 2 e 3**: concluídas.
- **Trilhas 4 e 5**: registradas para continuidade futura.

---

## Matriz Resumo de Priorização

| Trilha | Foco | Impacto | Esforço | Status |
| --- | --- | --- | --- | --- |
| **1. Confiabilidade & Bugs Sutis** | Corrigir race conditions, bugs de concorrência no Blazor/EF e vazamento de conexão RabbitMQ | Alto | Baixo | **Concluída** |
| **2. Banco de Dados & Migrations** | EF Core Migrations por módulo + índices faltantes para o dashboard de Ops | Alto | Médio | **Concluída** |
| **3. Segurança & Proteção de Dados** | Proteção de segredos (`AuthHeaderValue`), API Keys na ingestão, OIDC no Admin e proteção SSRF | Alto | Médio–Alto | **Concluída** |
| **4. Qualidade & Cobertura de Testes** | Testes unitários dos módulos sem cobertura + testes de integração com PostgreSQL real (`SKIP LOCKED`) | Alto | Médio | **Parcial** *(testes de race condition, `OutboxWorker`, `ApiKeyService`, SSRF e segurança adicionados; falta ampliar `OpsService`/`TimelineService` e integração Postgres)* |
| **5. UX Admin, Operação & Extensibilidade** | Correção do formulário de destinos, padronização de idioma, edição/toggle de ativos, healthchecks reais e novos recursos | Médio | Baixo–Alto | **Pendente** |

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

## Trilha 4 — Qualidade e Cobertura de Testes

### 4.1 Ampliar testes unitários
- **Onde**: `tests/Chronoline.Tests/`
- **Status atual**: Já cobrimos `RetryPolicy`, `IngestionService` (incluindo race condition de idempotência) e cenários básicos de `OutboxWorker`.
- **Próximas suítes**:
  - `ConfigurationService` (validações de Broker/Callback, clamp de `MaxAttempts`/`InitialRetryDelaySeconds`, `GetDestinationsAsync` filtrando inativos, mascaramento de `AuthHeaderValue` no DTO).
  - `CallbackExecutor` (usando `HttpMessageHandler` fake: 2xx, 4xx não-retryable, 408/429/5xx retryable, timeout, erro de rede, truncamento de body em 8000 chars, headers customizados + auth header).
  - `OutboxWorker` (retry com backoff e comportamento quando claim é perdido).
  - `OpsService` e `TimelineService` (filtros de erro, composição de detalhes da DLQ com payload e histórico).

### 4.2 Testes de integração com PostgreSQL real
- **Problema**: O caminho de produção de `ClaimDueAsync` (`FOR UPDATE SKIP LOCKED`) e `FinalizeClaimAsync` (`ExecuteUpdateAsync`) **não é exercitado** pelo provider `InMemory`.
- **Proposta**: Adicionar projeto ou categoria de testes de integração usando **Testcontainers (`Testcontainers.PostgreSql`)** (ou connection string de teste) validando:
  - Migrations aplicando do zero em banco limpo.
  - Concorrência real de 2 workers simultâneos em `ClaimDueAsync` sem duplicar itens.
  - Race condition real de `Idempotency-Key` com `Task.WhenAll`.

---

## Trilha 5 — UX Admin, Operação e Evoluções Funcionais

### 5.1 Correção de estado compartilhado no formulário de destinos
- **Onde**: [`EventTypes.razor`](../src/Chronoline.Host/Components/Pages/EventTypes.razor)
- **Problema**: Todos os cards de `EventType` compartilham as mesmas variáveis (`_destinationName`, `_url`, etc.). Digitar em um card preenche todos os outros ao mesmo tempo.
- **Proposta**: Extrair um subcomponente `<DestinationForm EventTypeId="..." OnCreated="..." />` ou manter um dicionário de estado por `EventTypeId` (ou expandir o formulário sob demanda).

### 5.2 Padronização de idioma da UI
- **Onde**: [`MainLayout.razor`](../src/Chronoline.Host/Components/Layout/MainLayout.razor), [`Home.razor`](../src/Chronoline.Host/Components/Pages/Home.razor), [`EventTypes.razor`](../src/Chronoline.Host/Components/Pages/EventTypes.razor), [`Timeline.razor`](../src/Chronoline.Host/Components/Pages/Timeline.razor), [`Ops.razor`](../src/Chronoline.Host/Components/Pages/Ops.razor)
- **Problema**: Parte da interface está em inglês e a página de Operações está em português.
- **Proposta**: Unificar 100% em um único idioma (inglês ou português, a definir).

### 5.3 Completar gestão de Configuração (`IsActive` e Edição)
- **Onde**: `ConfigurationService`, `ConfigurationModule`, `EventTypes.razor`
- **Problema**: Tanto `EventType` quanto `Destination` possuem `IsActive`, mas não existe endpoint nem botão na UI para ativar/desativar ou editar um destino (ex.: atualizar URL, headers, retry ou pausar um destino com falha sem apagá-lo).
- **Proposta**: Adicionar `PATCH`/`PUT` para editar e alternar `IsActive` em `EventType` e `Destination`, além de suporte na UI (incluindo configurar `HttpMethod`, `Headers` customizados e `InitialRetryDelaySeconds`).

### 5.4 Observabilidade e Health Checks reais
- **Onde**: [`Program.cs`](../src/Chronoline.Host/Program.cs)
- **Problema**: `/health` sempre retorna `200 OK` mesmo se o PostgreSQL ou RabbitMQ estiverem fora.
- **Proposta**: Separar `/health/live` (liveness) e `/health/ready` (readiness checando PostgreSQL e, opcionalmente, RabbitMQ) + métricas OpenTelemetry básicas (eventos ingeridos, taxa de sucesso/falha de dispatch, lag da outbox).

### 5.5 Roadmap de produto (médio prazo)
- **Novos brokers** atrás de `IMessageBroker` (Kafka, Amazon SQS, Azure Service Bus).
- **Transformação/templates de payload** por destino (ex.: Scriban/Liquid ou envelope padrão com metadados do evento).
- **Política de retenção / limpeza** de `Outbox` concluída/descartada e `Attempts` antigos.

---

## Decisões em aberto para as próximas trilhas

1. **Segredos (`AuthHeaderValue`)**: Opção A (criptografado no snapshot) ou Opção B (resolvido por `DestinationId` no disparo)?
2. **Idioma da UI**: Padronizar toda a interface administrativa em **inglês** ou em **português**?
3. **Autenticação**: API Keys simples via config/banco + login local no Blazor, ou integração com IdP/OIDC?
4. **Testes de integração**: Usar **Testcontainers** com PostgreSQL real em projeto/categoria separada?
