# Painel de engenharia: configuração de homologação

A rota administrativa é `GET /api/engineering/overview?hours=24` (1, 24 ou 168).
A API usa a mesma permissão do Painel de Jobs, sem comandos administrativos.
O frontend nunca recebe credenciais, URLs internas das fontes, logs ou stack traces. SQL normalizada é a única
exceção: fica disponível sob demanda, em modal administrativo autenticado, para explicar as consultas caras.

Configure somente os segredos de leitura já aprovados, no ambiente do backend, nunca no navegador ou no Git:

| Grupo de configuração | Campos | Conteúdo |
|---|---|---|
| `EngineeringDashboard__Loki__` | `BaseUrl`, `ReadUser`, `ReadToken` | URL de leitura do Loki, sem sufixo de query. Consulta agrega os eventos HTTP concluídos. |
| `EngineeringDashboard__Sentinel__` | `BaseUrl`, `ReadToken` | URL interna já alcançável pela API e credencial aprovada. Usa somente os endpoints de histórico do host. Não publique porta, não monte Docker socket, nem reutilize token de administração sem aprovação. |
| `EngineeringDashboard__Prometheus__` | `BaseUrl`, `ReadUser`, `ReadToken` | URL de leitura Prometheus/Mimir que termina antes de `api/v1/query` (em algumas instâncias inclui `/prometheus`). Habilita a telemetria da API e do Postgres: API (p50/p95/p99, tráfego, rotas e runtime); Banco (conexões, sessões, locks, cache, tamanho, deadlocks, rollbacks e estatísticas por consulta). |
| `EngineeringDashboard__Prometheus__Queries__` | `ApiP95Milliseconds`, `S3`, `Sqs`, `Smtp`, `Tracking` | Sinais opcionais fora da aba API. Defina somente consultas de séries verificadas. Uma série por consulta; p95 em ms e estado binário (1 saudável, 0 falha), com janela de frescor na consulta. `{hours}` é substituído pelo período permitido. |

Continuidade é opcional: `LastBackupUnixSeconds` e `LastRestoreUnixSeconds` só recebem séries que comprovem upload e restauração, respectivamente. Não use a data de execução do job como prova de restauração.

Nenhuma configuração significa **Sem dados**; falha de acesso significa **Consulta indisponível**. A aba API
filtra por padrão rotas internas (`api/Operations/*` e `*JobExecutor*`) da experiência percebida, mas as
mantém disponíveis no diagnóstico para não escondê-las.
Loki mede o que chegou ao log de conclusão, não disponibilidade externa. A aba Banco lê exclusivamente
as séries do coletor PostgreSQL no Prometheus/Mimir e filtra `datname="sharebook"`, porque a mesma
instância hospeda outros bancos. O check do Postgres pela API permanece apenas como sinal complementar
de conectividade. `pg_stat_statements` expõe `queryid`, chamadas e tempo agregado; o texto SQL é removido
antes do remote write e nunca chega ao Grafana. Para tornar a lista legível, o administrador pode abrir uma
consulta: a API lê a SQL normalizada diretamente do Postgres, por `queryid`, em endpoint autenticado e sem
persistir, registrar ou devolver SQL ao Prometheus. Isso é enriquecimento sob demanda; métricas e tendências
continuam tendo o Mimir como fonte de verdade.
A API limita janelas, duração e tamanho de respostas e guarda o resultado por 45 segundos.
Se a API cair completamente, use Grafana/Coolify diretamente.

Para liberar: comparar os totais do Loki no Grafana; confirmar contrato e cadência do Sentinel na
rede autorizada; conferir acesso de administrador e recusa a conta comum; provar o significado de
cada série de dependência antes de ativar. Não houve integração automática, nova porta ou deploy.
