using System.Data.SqlClient;
using System.Globalization;
using System.Text.Json;
using Dapper;
using ServidorHorseLsi.Api.Infrastructure;

namespace ServidorHorseLsi.Api.Services;

public interface IContaClickService
{
    Task<Dictionary<string, object?>> AtualizaParcelasDoCobraAsync(
        JsonDocument? body,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Consulta no Click se parcelas estão baixadas:
    /// ID_SITUACAO_PARCELA=2 e/ou data de baixa (CONTAS_DETALHE.DATA_PAGAMENTO
    /// ou CONTAS_PAGAMENTO.DATA_PAGAMENTO / DATA_BAIXA),
    /// por CONTAS_DETALHE.ID (id_click) e/ou ID_ORIGINAL (id da conta no Cobra).
    /// </summary>
    Task<Dictionary<string, object?>> ConsultarSituacaoParcelasAsync(
        JsonDocument? body,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Integração Cobra → Click: apaga parcelas em aberto e gera as novas.
/// Não apaga parcela paga nem parcela vigente Asaas (pay_ futuro).
/// INTEGRADO = N para o Click processar localmente.
/// </summary>
public sealed class ContaClickService : IContaClickService
{
    private const int SituacaoAberto = 1;
    private const int SituacaoPago = 2;

    private readonly ISqlConnectionFactory _connections;
    private readonly ILogger<ContaClickService> _logger;

    public ContaClickService(ISqlConnectionFactory connections, ILogger<ContaClickService> logger)
    {
        _connections = connections;
        _logger = logger;
    }

    public async Task<Dictionary<string, object?>> ConsultarSituacaoParcelasAsync(
        JsonDocument? body,
        CancellationToken cancellationToken = default)
    {
        if (body is null)
            return JsonRowHelper.StatusObject("2", "Body JSON obrigatorio.");

        var root = body.RootElement;
        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            root = dataEl;

        var idsClick = ReadIntList(root, "ids_click", "id_click");
        var idsOriginais = ReadIntList(root, "ids_originais", "ids_cobra", "conta_ids");

        if (idsClick.Count == 0 && idsOriginais.Count == 0)
            return JsonRowHelper.StatusObject("2", "Informe ids_click e/ou ids_originais.");

        await using var conexao = _connections.CreateGestor();
        await conexao.OpenWithLabelAsync("Gestor", "GESTOR", cancellationToken);

        var colunas = new ColumnCache(conexao);
        await colunas.LoadAsync("CONTAS_DETALHE", "CONTAS_PAGAMENTO");
        var temIdOriginal = colunas.Existe("CONTAS_DETALHE", "ID_ORIGINAL");
        var temDataPagDetalhe = colunas.Existe("CONTAS_DETALHE", "DATA_PAGAMENTO");
        var temPagamento = colunas.Existe("CONTAS_PAGAMENTO", "ID");
        var temDataPagPagamento = colunas.Existe("CONTAS_PAGAMENTO", "DATA_PAGAMENTO");
        var temDataBaixaPagamento = colunas.Existe("CONTAS_PAGAMENTO", "DATA_BAIXA");

        // [MEXIDO-SAAS] Baixa no Click: data em DETALHE e/ou CONTAS_PAGAMENTO (DATA_PAGAMENTO / DATA_BAIXA)
        var exprDataBaixa = MontarExpressaoDataBaixa(
            temDataPagDetalhe, temPagamento, temDataPagPagamento, temDataBaixaPagamento);
        var joinPagamento = "";
        if (temPagamento && (temDataPagPagamento || temDataBaixaPagamento))
        {
            var colsPg = new List<string>
            {
                temDataPagPagamento
                    ? "pg.DATA_PAGAMENTO AS PG_DATA_PAGAMENTO"
                    : "CAST(NULL AS DATETIME) AS PG_DATA_PAGAMENTO"
            };
            if (temDataBaixaPagamento)
                colsPg.Add("pg.DATA_BAIXA AS PG_DATA_BAIXA");

            // ORDER BY só com colunas (SQL Server rejeita constante no ORDER BY)
            var orderPg = new List<string>();
            if (temDataBaixaPagamento)
                orderPg.Add("pg.DATA_BAIXA DESC");
            if (temDataPagPagamento)
                orderPg.Add("pg.DATA_PAGAMENTO DESC");
            orderPg.Add("pg.ID DESC");

            joinPagamento = $"""
               OUTER APPLY (
                   SELECT TOP 1 {string.Join(", ", colsPg)}
                     FROM CONTAS_PAGAMENTO pg WITH (NOLOCK)
                    WHERE pg.ID_CONTAS_DETALHES = d.ID
                    ORDER BY {string.Join(", ", orderPg)}
               ) pg
              """;
        }

        var porClick = new Dictionary<int, Dictionary<string, object?>>();
        var porOriginal = new Dictionary<int, Dictionary<string, object?>>();

        // Só usa CASE de data na ordenação se a expressão não for NULL constante
        var orderPorDataBaixa = exprDataBaixa.Contains("CAST(NULL", StringComparison.OrdinalIgnoreCase)
            ? ""
            : $"CASE WHEN {exprDataBaixa} IS NOT NULL THEN 0 ELSE 1 END,";

        if (idsClick.Count > 0)
        {
            var colOriginal = temIdOriginal ? "d.ID_ORIGINAL" : "CAST(NULL AS INT) AS ID_ORIGINAL";
            var sqlClick = $"""
                SELECT d.ID, d.ID_SITUACAO_PARCELA, d.CANCELADO, {colOriginal},
                       {exprDataBaixa} AS DATA_PAGAMENTO
                  FROM CONTAS_DETALHE d WITH (NOLOCK)
                  {joinPagamento}
                 WHERE d.ID IN @ids
                """;

            var rows = await conexao.QueryAsync(sqlClick, new { ids = idsClick });

            foreach (var row in rows)
            {
                var item = MontarSituacaoParcela(row);
                var id = Convert.ToInt32(item["id_click"] ?? 0);
                if (id > 0)
                    porClick[id] = item;
            }
        }

        if (temIdOriginal && idsOriginais.Count > 0)
        {
            // Preferir ativo + com data de baixa / situacao paga
            var sqlOrig = $"""
                SELECT d.ID, d.ID_ORIGINAL, d.ID_SITUACAO_PARCELA, d.CANCELADO,
                       {exprDataBaixa} AS DATA_PAGAMENTO
                  FROM CONTAS_DETALHE d WITH (NOLOCK)
                  {joinPagamento}
                 WHERE d.ID_ORIGINAL IN @ids
                 ORDER BY
                    CASE WHEN ISNULL(d.CANCELADO, 'N') = 'S' THEN 1 ELSE 0 END,
                    {orderPorDataBaixa}
                    CASE WHEN d.ID_SITUACAO_PARCELA = @pago THEN 0 ELSE 1 END,
                    d.ID DESC
                """;

            var rows = await conexao.QueryAsync(sqlOrig, new { ids = idsOriginais, pago = SituacaoPago });

            foreach (var row in rows)
            {
                var item = MontarSituacaoParcela(row);
                var idOrig = Convert.ToInt32(item["id_original"] ?? 0);
                if (idOrig <= 0)
                    continue;
                if (!porOriginal.ContainsKey(idOrig))
                    porOriginal[idOrig] = item;
            }
        }

        var lista = new List<Dictionary<string, object?>>();
        var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in idsClick)
        {
            if (porClick.TryGetValue(id, out var item))
            {
                var key = "c:" + item["id_click"];
                if (vistos.Add(key))
                    lista.Add(item);
            }
            else
            {
                lista.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["id_click"] = id,
                    ["id_original"] = null,
                    ["encontrada"] = false,
                    ["baixada"] = false,
                    ["situacao"] = null,
                    ["data_pagamento"] = null,
                    ["cancelado"] = null,
                });
            }
        }

        foreach (var id in idsOriginais)
        {
            if (porOriginal.TryGetValue(id, out var item))
            {
                var key = "c:" + item["id_click"];
                if (vistos.Add(key))
                    lista.Add(item);
            }
            else if (!lista.Any(x => Convert.ToInt32(x.GetValueOrDefault("id_original") ?? 0) == id))
            {
                lista.Add(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["id_click"] = null,
                    ["id_original"] = id,
                    ["encontrada"] = false,
                    ["baixada"] = false,
                    ["situacao"] = null,
                    ["data_pagamento"] = null,
                    ["cancelado"] = null,
                });
            }
        }

        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["status"] = "1",
            ["total"] = lista.Count,
            ["baixadas"] = lista.Count(x => x.TryGetValue("baixada", out var b) && b is true),
            ["parcelas"] = lista,
        };
    }

    private static Dictionary<string, object?> MontarSituacaoParcela(object row)
    {
        var dict = JsonRowHelper.ToLowerDictionary(row);
        var idClick = dict.TryGetValue("id", out var idVal) && idVal is not null
            ? Convert.ToInt32(idVal, CultureInfo.InvariantCulture)
            : 0;
        var idOriginal = dict.TryGetValue("id_original", out var origVal) && origVal is not null && origVal is not DBNull
            ? Convert.ToInt32(origVal, CultureInfo.InvariantCulture)
            : 0;
        var situacao = dict.TryGetValue("id_situacao_parcela", out var sitVal) && sitVal is not null
            ? Convert.ToInt32(sitVal, CultureInfo.InvariantCulture)
            : 0;
        var cancelado = dict.TryGetValue("cancelado", out var cancVal)
            ? Convert.ToString(cancVal, CultureInfo.InvariantCulture)?.Trim().ToUpperInvariant()
            : null;
        var dataPag = dict.TryGetValue("data_pagamento", out var dtVal) && dtVal is DateTime dt
            ? dt.ToString("yyyy-MM-dd")
            : (dtVal is not null && dtVal is not DBNull
                ? Convert.ToDateTime(dtVal, CultureInfo.InvariantCulture).ToString("yyyy-MM-dd")
                : null);

        var estaCancelado = cancelado is "S" or "1";
        // [MEXIDO-SAAS] Baixa = situacao 2 OU data de baixa preenchida (DETALHE / CONTAS_PAGAMENTO)
        var baixada = !estaCancelado
            && (situacao == SituacaoPago || !string.IsNullOrEmpty(dataPag));

        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["id_click"] = idClick > 0 ? idClick : null,
            ["id_original"] = idOriginal > 0 ? idOriginal : null,
            // Cancelado = sem vínculo útil (ex.: DETALHE avulso empurrado e depois cancelado)
            ["encontrada"] = !estaCancelado,
            ["baixada"] = baixada,
            ["situacao"] = situacao,
            ["data_pagamento"] = dataPag,
            ["data_baixa"] = dataPag,
            ["cancelado"] = cancelado,
        };
    }

    /// <summary>
    /// COALESCE da data de baixa: DETALHE.DATA_PAGAMENTO, CONTAS_PAGAMENTO.DATA_PAGAMENTO, DATA_BAIXA.
    /// </summary>
    private static string MontarExpressaoDataBaixa(
        bool temDataPagDetalhe,
        bool temPagamento,
        bool temDataPagPagamento,
        bool temDataBaixaPagamento)
    {
        var partes = new List<string>();
        if (temDataPagDetalhe)
            partes.Add("d.DATA_PAGAMENTO");
        if (temPagamento && temDataPagPagamento)
            partes.Add("pg.PG_DATA_PAGAMENTO");
        if (temPagamento && temDataBaixaPagamento)
            partes.Add("pg.PG_DATA_BAIXA");

        if (partes.Count == 0)
            return "CAST(NULL AS DATETIME)";
        if (partes.Count == 1)
            return partes[0];
        return "COALESCE(" + string.Join(", ", partes) + ")";
    }

    private static List<int> ReadIntList(JsonElement root, params string[] names)
    {
        var result = new List<int>();
        foreach (var name in names)
        {
            if (!TryGetProperty(root, name, out var el))
                continue;

            if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n) && n > 0)
                        result.Add(n);
                    else if (int.TryParse(item.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out n) && n > 0)
                        result.Add(n);
                }
            }
            else if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var single) && single > 0)
            {
                result.Add(single);
            }
            else if (int.TryParse(el.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out single) && single > 0)
            {
                result.Add(single);
            }
        }

        return result.Distinct().ToList();
    }

    public async Task<Dictionary<string, object?>> AtualizaParcelasDoCobraAsync(
        JsonDocument? body,
        CancellationToken cancellationToken = default)
    {
        if (body is null)
            return JsonRowHelper.StatusObject("2", "Body JSON obrigatorio.");

        var root = body.RootElement;
        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            root = dataEl;

        var idClickContrato = ReadInt(root, "id_click", "id_click_contrato", "ID_CONTRATO");
        if (idClickContrato <= 0)
            return JsonRowHelper.StatusObject("2", "id_click do contrato e obrigatorio.");

        var parcelas = ReadArray(root, "parcelas", "contas");

        await using var conexao = _connections.CreateGestor();
        await conexao.OpenWithLabelAsync("Gestor", "GESTOR", cancellationToken);

        var contrato = await conexao.QueryFirstOrDefaultAsync(
            "SELECT ID, ID_CLIENTE, ID_ORIGINAL FROM CONTRATOS WHERE ID = @id",
            new { id = idClickContrato });

        if (contrato is null)
            return JsonRowHelper.StatusObject("2", $"Contrato ID {idClickContrato} nao encontrado no Click.");

        var idPessoa = GetDynamicInt(contrato, "ID_CLIENTE");
        var payloadPessoa = ReadInt(root, "id_click_cliente", "ID_PESSOA", "id_pessoa");
        if (payloadPessoa > 0)
            idPessoa = payloadPessoa;

        if (idPessoa <= 0)
            return JsonRowHelper.StatusObject("2", "Contrato sem ID_CLIENTE no Click.");

        var colunas = new ColumnCache(conexao);
        await colunas.LoadAsync("CONTAS_PARCELAS", "CONTAS_DETALHE", "CONTAS_PAGAMENTO");

        var tipoPagamento = await conexao.ExecuteScalarAsync<int?>(
            """
            SELECT TOP 1 ID_TIPO_PAGAMENTO
            FROM CONTAS_PARCELAS
            WHERE ID_CONTRATO = @id AND ID_TIPO_PAGAMENTO IS NOT NULL
            """,
            new { id = idClickContrato });

        await using var tx = conexao.BeginTransaction();
        var resultados = new List<Dictionary<string, object?>>();
        var apagadas = 0;

        try
        {
            // forma_pagamento_id do contrato no Cobra = CONTRATOS.ID_MODALIDADE_PLANO
            var formaPagamento = ReadInt(root, "forma_pagamento_id", "ID_MODALIDADE_PLANO");
            if (formaPagamento > 0)
            {
                await conexao.ExecuteAsync(
                    "UPDATE CONTRATOS SET ID_MODALIDADE_PLANO = @formaPagamento WHERE ID = @id",
                    new { formaPagamento, id = idClickContrato },
                    tx);
            }

            var idsPreservar = await ColetarIdsPreservarAsync(conexao, tx, idClickContrato, parcelas);
            apagadas = await ApagarParcelasAbertasAsync(conexao, tx, idClickContrato, idsPreservar);

            var numeroDocumento = ReadString(root, "numero_documento", "NUMERO_DOCUMENTO");
            if (string.IsNullOrWhiteSpace(numeroDocumento))
            {
                foreach (var p in parcelas)
                {
                    numeroDocumento = ReadString(p, "numero_documento", "NUMERO_DOCUMENTO");
                    if (!string.IsNullOrWhiteSpace(numeroDocumento))
                        break;
                }
            }
            if (string.IsNullOrWhiteSpace(numeroDocumento))
                numeroDocumento = $"Contrato {idClickContrato}";

            var cabecalho = new CabecalhoParcelas
            {
                Id = await LocalizarCabecalhoAsync(conexao, tx, idClickContrato),
                NumeroDocumento = Trunc(numeroDocumento!, 50)
            };

            // Cabeçalho já existente: grava/atualiza NUMERO_DOCUMENTO (antes ficava null)
            if (cabecalho.Id > 0
                && !string.IsNullOrWhiteSpace(cabecalho.NumeroDocumento)
                && colunas.Existe("CONTAS_PARCELAS", "NUMERO_DOCUMENTO"))
            {
                await UpdateAsync(
                    conexao,
                    tx,
                    colunas,
                    "CONTAS_PARCELAS",
                    cabecalho.Id,
                    new Dictionary<string, object?>
                    {
                        ["NUMERO_DOCUMENTO"] = cabecalho.NumeroDocumento
                    });
            }

            foreach (var parcela in parcelas)
            {
                resultados.Add(await GerarParcelaAsync(
                    conexao,
                    tx,
                    colunas,
                    idClickContrato,
                    idPessoa,
                    tipoPagamento,
                    cabecalho,
                    parcela));
            }

            tx.Commit();
        }
        catch (Exception ex)
        {
            tx.Rollback();
            _logger.LogError(ex, "Falha ao gravar parcelas Cobra no Click contrato {Id}", idClickContrato);
            return JsonRowHelper.StatusObject("2", "Falha ao gravar parcelas no Click: " + ex.Message);
        }

        await AtualizarAutoIncParcelasAsync(conexao);

        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["status"] = "1",
            ["erro"] = "Parcelas recriadas no Click.",
            ["id_click"] = idClickContrato,
            ["apagadas"] = apagadas,
            ["processadas"] = resultados.Count,
            ["parcelas"] = resultados
        };
    }

    private static async Task<HashSet<int>> ColetarIdsPreservarAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        int idContrato,
        List<JsonElement> parcelas)
    {
        var ids = new HashSet<int>();

        var pagas = await conexao.QueryAsync<int>(
            """
            SELECT d.ID
            FROM CONTAS_DETALHE d
            INNER JOIN CONTAS_PARCELAS p ON p.ID = d.ID_CONTAS_PARCELAS
            WHERE p.ID_CONTRATO = @idContrato
              AND d.ID_SITUACAO_PARCELA = @pago
            """,
            new { idContrato, pago = SituacaoPago },
            tx);

        foreach (var id in pagas)
            ids.Add(id);

        foreach (var parcela in parcelas)
        {
            if (!ReadBool(parcela, "preservar"))
                continue;

            var contaId = ReadInt(parcela, "conta_id", "ID_ORIGINAL", "id_cobra");
            var idDetalhePayload = ReadInt(parcela, "id_click", "ID", "id_click_detalhe");
            var vencimento = ReadDate(parcela, "dt_vencimento", "DATA_VENCIMENTO") ?? DateTime.Today;
            var existente = await LocalizarDetalheAsync(
                conexao, tx, idContrato, contaId, idDetalhePayload, vencimento);

            if (existente is not null)
            {
                var id = GetDynamicInt(existente, "ID");
                if (id > 0)
                    ids.Add(id);
            }
        }

        return ids;
    }

    private static async Task<int> ApagarParcelasAbertasAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        int idContrato,
        HashSet<int> idsPreservar)
    {
        var preservar = idsPreservar.Count == 0 ? new[] { 0 } : idsPreservar.ToArray();

        var detalhes = (await conexao.QueryAsync<(int Id, int IdParcelas)>(
            """
            SELECT d.ID AS Id, d.ID_CONTAS_PARCELAS AS IdParcelas
            FROM CONTAS_DETALHE d
            INNER JOIN CONTAS_PARCELAS p ON p.ID = d.ID_CONTAS_PARCELAS
            WHERE p.ID_CONTRATO = @idContrato
              AND d.ID_SITUACAO_PARCELA <> @pago
              AND d.ID NOT IN @preservar
            """,
            new { idContrato, pago = SituacaoPago, preservar },
            tx)).ToList();

        if (detalhes.Count == 0)
            return 0;

        var idsDetalhe = detalhes.Select(d => d.Id).Distinct().ToArray();
        var idsParcelas = detalhes.Select(d => d.IdParcelas).Distinct().ToArray();

        await conexao.ExecuteAsync(
            "DELETE FROM CONTAS_PAGAMENTO WHERE ID_CONTAS_DETALHES IN @idsDetalhe",
            new { idsDetalhe },
            tx);

        await conexao.ExecuteAsync(
            "DELETE FROM CONTAS_DETALHE WHERE ID IN @idsDetalhe",
            new { idsDetalhe },
            tx);

        // Um por vez: a trigger TGR_CONTAS_PARCELAS só aceita uma linha por comando
        foreach (var idParcelas in idsParcelas)
        {
            await conexao.ExecuteAsync(
                """
                DELETE FROM CONTAS_PARCELAS
                WHERE ID = @idParcelas
                  AND NOT EXISTS (
                      SELECT 1 FROM CONTAS_DETALHE d WHERE d.ID_CONTAS_PARCELAS = CONTAS_PARCELAS.ID
                  )
                """,
                new { idParcelas },
                tx);
        }

        return idsDetalhe.Length;
    }

    private async Task<Dictionary<string, object?>> GerarParcelaAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        ColumnCache colunas,
        int idContrato,
        int idPessoa,
        int? tipoPagamento,
        CabecalhoParcelas cabecalho,
        JsonElement parcela)
    {
        var contaId = ReadInt(parcela, "conta_id", "ID_ORIGINAL", "id_cobra");
        var idDetalhePayload = ReadInt(parcela, "id_click", "ID", "id_click_detalhe");
        var numero = ReadInt(parcela, "parcela", "NUMERO_PARCELA");
        if (numero <= 0)
            numero = 1;

        var statusCobra = ReadInt(parcela, "status_conta_id", "ID_SITUACAO_PARCELA");
        var canceladoPayload = (ReadString(parcela, "cancelado", "CANCELADO") ?? "N").ToUpperInvariant();
        var cancelar = canceladoPayload is "S" or "1"
            || statusCobra is 3 or 4;
        var preservar = ReadBool(parcela, "preservar");
        // [MEXIDO-SAAS] Cobra manda status 2 = baixa no Click (CONTAS_DETALHE + CONTAS_PAGAMENTO)
        var situacao = statusCobra == SituacaoPago && !cancelar ? SituacaoPago : SituacaoAberto;

        if (cancelar)
            return ResultadoParcela(contaId, 0, "ignorado");

        var vencimento = ReadDate(parcela, "dt_vencimento", "DATA_VENCIMENTO") ?? DateTime.Today;
        var emissao = ReadDate(parcela, "dt_emissao", "DATA_LANCAMENTO") ?? vencimento;
        var pagamento = ReadDate(parcela, "dt_pagamento", "DATA_PAGAMENTO");
        if (situacao == SituacaoPago && pagamento is null)
            pagamento = vencimento;
        var valor = ReadDecimal(parcela, "valor", "VALOR") ?? 0m;
        var valorPago = ReadDecimal(parcela, "valor_pago", "VALOR_PAGO") ?? 0m;
        if (situacao == SituacaoPago && valorPago <= 0m)
            valorPago = valor;
        var valorJuros = ReadDecimal(parcela, "valor_juros", "VALOR_JUROS") ?? 0m;
        var valorMulta = ReadDecimal(parcela, "valor_multa", "VALOR_MULTA") ?? 0m;
        var historico = ReadString(parcela, "obs", "HISTORICO_DETALHE", "HISTORICO") ?? "";
        var link = ReadString(parcela, "link_pagamento", "LINK_BOLETO");
        var idCobranca = ReadString(parcela, "id_cobranca", "NUM_COB_BOLETO", "NOSSO_NUMERO");
        var numeroDocParcela = ReadString(parcela, "numero_documento", "NUMERO_DOCUMENTO");
        if (!string.IsNullOrWhiteSpace(numeroDocParcela) && string.IsNullOrWhiteSpace(cabecalho.NumeroDocumento))
            cabecalho.NumeroDocumento = Trunc(numeroDocParcela!, 50);

        var existente = await LocalizarDetalheAsync(
            conexao, tx, idContrato, contaId, idDetalhePayload, vencimento);

        if (existente is not null)
        {
            var idExistente = GetDynamicInt(existente, "ID");
            var situacaoExistente = GetDynamicInt(existente, "ID_SITUACAO_PARCELA");

            // Já paga no Click: não reabre; só amarra ID_ORIGINAL se vier do Cobra
            if (situacaoExistente == SituacaoPago && situacao != SituacaoPago)
            {
                if (contaId > 0 && colunas.Existe("CONTAS_DETALHE", "ID_ORIGINAL"))
                {
                    await UpdateAsync(conexao, tx, colunas, "CONTAS_DETALHE", idExistente,
                        new Dictionary<string, object?> { ["ID_ORIGINAL"] = contaId });
                }
                return ResultadoParcela(contaId, idExistente, "pago");
            }

            if (preservar && situacaoExistente != SituacaoPago && situacao != SituacaoPago)
            {
                // [MEXIDO-SAAS] Aberta preservada (Asaas futuro): atualiza valor/venc/histórico
                var camposDetalhe = new Dictionary<string, object?>
                {
                    ["NUMERO_PARCELA"] = numero,
                    ["VALOR"] = valor,
                    ["DATA_VENCIMENTO"] = vencimento.Date
                };
                if (!string.IsNullOrWhiteSpace(historico))
                    camposDetalhe["HISTORICO_DETALHE"] = Trunc(historico, 500);
                if (valorJuros != 0m)
                    camposDetalhe["VALOR_JUROS"] = valorJuros;
                if (valorMulta != 0m)
                    camposDetalhe["VALOR_MULTA"] = valorMulta;
                if (!string.IsNullOrWhiteSpace(link))
                {
                    camposDetalhe["LINK_BOLETO"] = link;
                    if (!string.IsNullOrWhiteSpace(idCobranca))
                        camposDetalhe["NUM_COB_BOLETO"] = Trunc(idCobranca, 80);
                }
                AdicionarIntegradoN(camposDetalhe, colunas, "CONTAS_DETALHE");
                await UpdateAsync(conexao, tx, colunas, "CONTAS_DETALHE", idExistente, camposDetalhe);
                var idParc = GetDynamicInt(existente, "ID_CONTAS_PARCELAS");
                if (idParc > 0)
                    await AplicarIntegradoNAsync(conexao, tx, colunas, "CONTAS_PARCELAS", idParc);

                return ResultadoParcela(contaId, idExistente, "preservado");
            }

            // Baixa (ou atualização) do detalhe existente
            await UpdateDetalheAsync(
                conexao, tx, colunas, idExistente, numero, situacao, vencimento,
                pagamento, valor, valorPago, valorJuros, valorMulta, historico, link,
                idCobranca, contaId, false);

            if (situacao == SituacaoPago && pagamento is not null)
            {
                await GarantirPagamentoAsync(
                    conexao, tx, colunas, idExistente, pagamento.Value, valorPago, valorJuros, valorMulta, contaId);
            }

            var idParcExist = GetDynamicInt(existente, "ID_CONTAS_PARCELAS");
            if (idParcExist > 0)
                await AplicarIntegradoNAsync(conexao, tx, colunas, "CONTAS_PARCELAS", idParcExist);

            return ResultadoParcela(contaId, idExistente, situacao == SituacaoPago ? "baixado" : "atualizado");
        }

        // Todas as parcelas do contrato ficam como detalhes de um único cabeçalho (CONTAS_PARCELAS)
        if (cabecalho.Id <= 0)
        {
            cabecalho.Id = await NextIdAsync(conexao, tx, "CONTAS_PARCELAS");
            await InsertParcelasAsync(
                conexao, tx, colunas, cabecalho.Id, idContrato, idPessoa, tipoPagamento,
                emissao, vencimento, historico, cabecalho.NumeroDocumento, 0, false);
        }

        var idParcelas = cabecalho.Id;
        var idDetalhe = await NextIdAsync(conexao, tx, "CONTAS_DETALHE");
        await InsertDetalheAsync(
            conexao, tx, colunas, idDetalhe, idParcelas, numero, situacao, vencimento,
            pagamento, valor, valorPago, valorJuros, valorMulta, historico, link,
            idCobranca, contaId, false);

        if (situacao == SituacaoPago && pagamento is not null)
        {
            await GarantirPagamentoAsync(
                conexao, tx, colunas, idDetalhe, pagamento.Value, valorPago, valorJuros, valorMulta, contaId);
        }

        return ResultadoParcela(contaId, idDetalhe, situacao == SituacaoPago ? "criado_pago" : "criado");
    }

    private sealed class CabecalhoParcelas
    {
        public int Id { get; set; }
        public string? NumeroDocumento { get; set; }
    }

    /// <summary>
    /// Cabeçalho (CONTAS_PARCELAS) onde entram os detalhes do contrato: o mais recente que já tem
    /// detalhes; sem nenhum, o mais recente não cancelado. 0 = criar.
    /// </summary>
    private static async Task<int> LocalizarCabecalhoAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        int idContrato)
    {
        var id = await conexao.ExecuteScalarAsync<int?>(
            """
            SELECT TOP 1 p.ID
            FROM CONTAS_PARCELAS p
            WHERE p.ID_CONTRATO = @idContrato
              AND ISNULL(p.CANCELADO, 'N') <> 'S'
            ORDER BY
              CASE WHEN EXISTS (SELECT 1 FROM CONTAS_DETALHE d WHERE d.ID_CONTAS_PARCELAS = p.ID) THEN 0 ELSE 1 END,
              p.ID DESC
            """,
            new { idContrato },
            tx);

        return id ?? 0;
    }

    private static async Task<dynamic?> LocalizarDetalheAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        int idContrato,
        int contaId,
        int idDetalhePayload,
        DateTime vencimento)
    {
        if (contaId > 0)
        {
            var porOriginal = await conexao.QueryFirstOrDefaultAsync(
                """
                SELECT d.ID, d.ID_CONTAS_PARCELAS, d.ID_SITUACAO_PARCELA, d.CANCELADO
                FROM CONTAS_DETALHE d
                INNER JOIN CONTAS_PARCELAS p ON p.ID = d.ID_CONTAS_PARCELAS
                WHERE p.ID_CONTRATO = @idContrato AND d.ID_ORIGINAL = @contaId
                """,
                new { idContrato, contaId },
                tx);
            if (porOriginal is not null)
                return porOriginal;
        }

        if (idDetalhePayload > 0)
        {
            var porId = await conexao.QueryFirstOrDefaultAsync(
                """
                SELECT d.ID, d.ID_CONTAS_PARCELAS, d.ID_SITUACAO_PARCELA, d.CANCELADO
                FROM CONTAS_DETALHE d
                INNER JOIN CONTAS_PARCELAS p ON p.ID = d.ID_CONTAS_PARCELAS
                WHERE p.ID_CONTRATO = @idContrato AND d.ID = @idDetalhePayload
                """,
                new { idContrato, idDetalhePayload },
                tx);
            if (porId is not null)
                return porId;
        }

        return await conexao.QueryFirstOrDefaultAsync(
            """
            SELECT d.ID, d.ID_CONTAS_PARCELAS, d.ID_SITUACAO_PARCELA, d.CANCELADO
            FROM CONTAS_DETALHE d
            INNER JOIN CONTAS_PARCELAS p ON p.ID = d.ID_CONTAS_PARCELAS
            WHERE p.ID_CONTRATO = @idContrato
              AND ISNULL(d.CANCELADO, 'N') <> 'S'
              AND d.ID_SITUACAO_PARCELA = @aberto
              AND YEAR(d.DATA_VENCIMENTO) = @ano
              AND MONTH(d.DATA_VENCIMENTO) = @mes
            """,
            new
            {
                idContrato,
                aberto = SituacaoAberto,
                ano = vencimento.Year,
                mes = vencimento.Month
            },
            tx);
    }

    private async Task InsertParcelasAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        ColumnCache colunas,
        int id,
        int idContrato,
        int idPessoa,
        int? tipoPagamento,
        DateTime emissao,
        DateTime vencimento,
        string historico,
        string? numeroDocumento,
        int contaId,
        bool cancelar)
    {
        var campos = new Dictionary<string, object?>
        {
            ["ID"] = id,
            ["ID_CONTRATO"] = idContrato,
            ["ID_PESSOA"] = idPessoa,
            ["TIPO"] = "R",
            ["DATA_LANCAMENTO"] = emissao.Date,
            ["PRIMEIRO_VENCIMENTO"] = vencimento.Date,
            ["HISTORICO"] = Trunc(historico, 255),
            ["CANCELADO"] = cancelar ? "S" : "N"
        };
        if (!string.IsNullOrWhiteSpace(numeroDocumento) && colunas.Existe("CONTAS_PARCELAS", "NUMERO_DOCUMENTO"))
            campos["NUMERO_DOCUMENTO"] = Trunc(numeroDocumento!, 50);
        AdicionarClassificacaoPadrao(campos);
        if (tipoPagamento is > 0)
            campos["ID_TIPO_PAGAMENTO"] = tipoPagamento.Value;
        if (contaId > 0)
            campos["ID_ORIGINAL"] = contaId;

        AdicionarIntegradoN(campos, colunas, "CONTAS_PARCELAS");
        await InsertAsync(conexao, tx, colunas, "CONTAS_PARCELAS", campos);
    }

    private async Task UpdateParcelasAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        ColumnCache colunas,
        int id,
        DateTime emissao,
        DateTime vencimento,
        string historico,
        int contaId,
        bool cancelar)
    {
        var campos = new Dictionary<string, object?>
        {
            ["DATA_LANCAMENTO"] = emissao.Date,
            ["PRIMEIRO_VENCIMENTO"] = vencimento.Date,
            ["HISTORICO"] = Trunc(historico, 255),
            ["CANCELADO"] = cancelar ? "S" : "N"
        };
        AdicionarClassificacaoPadrao(campos);
        if (contaId > 0)
            campos["ID_ORIGINAL"] = contaId;
        AdicionarIntegradoN(campos, colunas, "CONTAS_PARCELAS");
        await UpdateAsync(conexao, tx, colunas, "CONTAS_PARCELAS", id, campos);
    }

    // Empresa, plano de contas e centro de custo fixos do Click
    private static void AdicionarClassificacaoPadrao(Dictionary<string, object?> campos)
    {
        campos["ID_EMPRESA"] = 1;
        campos["ID_PLANO_CONTA"] = 1;
        campos["ID_CENTRO_CUSTO"] = 1;
    }

    private async Task InsertDetalheAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        ColumnCache colunas,
        int id,
        int idParcelas,
        int numero,
        int situacao,
        DateTime vencimento,
        DateTime? pagamento,
        decimal valor,
        decimal valorPago,
        decimal valorJuros,
        decimal valorMulta,
        string historico,
        string? link,
        string? idCobranca,
        int contaId,
        bool cancelar)
    {
        var campos = new Dictionary<string, object?>
        {
            ["ID"] = id,
            ["ID_CONTAS_PARCELAS"] = idParcelas,
            ["NUMERO_PARCELA"] = numero,
            ["ID_SITUACAO_PARCELA"] = situacao,
            ["DATA_VENCIMENTO"] = vencimento.Date,
            ["DATA_PAGAMENTO"] = pagamento?.Date,
            ["VALOR"] = valor,
            ["VALOR_PAGO"] = valorPago,
            ["VALOR_JUROS"] = valorJuros,
            ["VALOR_MULTA"] = valorMulta,
            ["HISTORICO_DETALHE"] = Trunc(historico, 255),
            ["LINK_BOLETO"] = link,
            ["NUM_COB_BOLETO"] = Trunc(idCobranca, 80),
            ["CANCELADO"] = cancelar ? "S" : "N"
        };
        if (contaId > 0)
            campos["ID_ORIGINAL"] = contaId;
        AdicionarIntegradoN(campos, colunas, "CONTAS_DETALHE");
        await InsertAsync(conexao, tx, colunas, "CONTAS_DETALHE", campos);
    }

    private async Task UpdateDetalheAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        ColumnCache colunas,
        int id,
        int numero,
        int situacao,
        DateTime vencimento,
        DateTime? pagamento,
        decimal valor,
        decimal valorPago,
        decimal valorJuros,
        decimal valorMulta,
        string historico,
        string? link,
        string? idCobranca,
        int contaId,
        bool cancelar)
    {
        var campos = new Dictionary<string, object?>
        {
            ["NUMERO_PARCELA"] = numero,
            ["ID_SITUACAO_PARCELA"] = situacao,
            ["DATA_VENCIMENTO"] = vencimento.Date,
            ["DATA_PAGAMENTO"] = pagamento?.Date,
            ["VALOR"] = valor,
            ["VALOR_PAGO"] = valorPago,
            ["VALOR_JUROS"] = valorJuros,
            ["VALOR_MULTA"] = valorMulta,
            ["HISTORICO_DETALHE"] = Trunc(historico, 255),
            ["LINK_BOLETO"] = link,
            ["NUM_COB_BOLETO"] = Trunc(idCobranca, 80),
            ["CANCELADO"] = cancelar ? "S" : "N"
        };
        if (contaId > 0)
            campos["ID_ORIGINAL"] = contaId;
        AdicionarIntegradoN(campos, colunas, "CONTAS_DETALHE");
        await UpdateAsync(conexao, tx, colunas, "CONTAS_DETALHE", id, campos);
    }

    private async Task GarantirPagamentoAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        ColumnCache colunas,
        int idDetalhe,
        DateTime dataPagamento,
        decimal valorPago,
        decimal valorJuros,
        decimal valorMulta,
        int contaId)
    {
        if (!colunas.Existe("CONTAS_PAGAMENTO", "ID"))
            return;

        var jaTem = await conexao.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM CONTAS_PAGAMENTO WHERE ID_CONTAS_DETALHES = @idDetalhe",
            new { idDetalhe },
            tx);
        if (jaTem > 0)
        {
            var upd = new Dictionary<string, object?>
            {
                ["DATA_PAGAMENTO"] = dataPagamento.Date,
                ["VALOR"] = valorPago
            };
            if (contaId > 0)
                upd["ID_ORIGINAL"] = contaId;
            AdicionarIntegradoN(upd, colunas, "CONTAS_PAGAMENTO");

            if (colunas.Existe("CONTAS_PAGAMENTO", "VALOR_JUROS"))
                upd["VALOR_JUROS"] = valorJuros;
            if (colunas.Existe("CONTAS_PAGAMENTO", "VALOR_MULTA"))
                upd["VALOR_MULTA"] = valorMulta;

            var sets = new List<string>();
            var param = new DynamicParameters();
            foreach (var kv in upd)
            {
                if (!colunas.Existe("CONTAS_PAGAMENTO", kv.Key))
                    continue;
                sets.Add($"{kv.Key} = @{kv.Key}");
                param.Add(kv.Key, kv.Value is DBNull ? null : kv.Value);
            }

            if (sets.Count == 0)
                return;

            param.Add("idDetalhe", idDetalhe);
            await conexao.ExecuteAsync(
                $"UPDATE CONTAS_PAGAMENTO SET {string.Join(", ", sets)} WHERE ID_CONTAS_DETALHES = @idDetalhe",
                param,
                tx);
            return;
        }

        var idPag = await NextIdAsync(conexao, tx, "CONTAS_PAGAMENTO");
        var campos = new Dictionary<string, object?>
        {
            ["ID"] = idPag,
            ["ID_CONTAS_DETALHES"] = idDetalhe,
            ["DATA_PAGAMENTO"] = dataPagamento.Date,
            ["VALOR"] = valorPago
        };
        if (colunas.Existe("CONTAS_PAGAMENTO", "VALOR_JUROS"))
            campos["VALOR_JUROS"] = valorJuros;
        if (colunas.Existe("CONTAS_PAGAMENTO", "VALOR_MULTA"))
            campos["VALOR_MULTA"] = valorMulta;
        if (contaId > 0)
            campos["ID_ORIGINAL"] = contaId;
        AdicionarIntegradoN(campos, colunas, "CONTAS_PAGAMENTO");
        await InsertAsync(conexao, tx, colunas, "CONTAS_PAGAMENTO", campos);
    }

    private async Task AplicarIntegradoNAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        ColumnCache colunas,
        string tabela,
        int id)
    {
        var campos = new Dictionary<string, object?>();
        AdicionarIntegradoN(campos, colunas, tabela);
        if (campos.Count == 0)
            return;
        await UpdateAsync(conexao, tx, colunas, tabela, id, campos);
    }

    private static void AdicionarIntegradoN(
        Dictionary<string, object?> campos,
        ColumnCache colunas,
        string tabela)
    {
        // Veio do Cobra: 'S' = ja sincronizado (nao reenviar). Click usa 'N' para marcar pendencia.
        if (colunas.Existe(tabela, "PENDENTE_COBRA"))
            campos["PENDENTE_COBRA"] = "S";

        if (!colunas.Existe(tabela, "INTEGRADO"))
            return;

        campos["INTEGRADO"] = colunas.EhBit(tabela, "INTEGRADO") ? 0 : "N";
    }

    private static async Task InsertAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        ColumnCache colunas,
        string tabela,
        Dictionary<string, object?> campos)
    {
        var validos = campos
            .Where(kv => colunas.Existe(tabela, kv.Key))
            .ToList();
        if (validos.Count == 0)
            return;

        var names = validos.Select(kv => kv.Key).ToList();
        var param = new DynamicParameters();
        foreach (var kv in validos)
            param.Add(kv.Key, kv.Value is DBNull ? null : kv.Value);

        var sql = $"INSERT INTO {tabela} ({string.Join(", ", names)}) VALUES ({string.Join(", ", names.Select(n => "@" + n))})";
        await conexao.ExecuteAsync(sql, param, tx);
    }

    private static async Task UpdateAsync(
        SqlConnection conexao,
        SqlTransaction tx,
        ColumnCache colunas,
        string tabela,
        int id,
        Dictionary<string, object?> campos)
    {
        var sets = new List<string>();
        var param = new DynamicParameters();
        foreach (var kv in campos)
        {
            if (!colunas.Existe(tabela, kv.Key) || kv.Key.Equals("ID", StringComparison.OrdinalIgnoreCase))
                continue;
            sets.Add($"{kv.Key} = @{kv.Key}");
            param.Add(kv.Key, kv.Value is DBNull ? null : kv.Value);
        }

        if (sets.Count == 0)
            return;

        param.Add("id", id);
        await conexao.ExecuteAsync(
            $"UPDATE {tabela} SET {string.Join(", ", sets)} WHERE ID = @id",
            param,
            tx);
    }

    // O Click gera o próximo ID pelo AUTO_INC; só sobe o contador para não devolver um ID já reservado por outro usuário
    private async Task AtualizarAutoIncParcelasAsync(SqlConnection conexao)
    {
        try
        {
            await conexao.ExecuteAsync(
                """
                UPDATE AUTO_INC
                   SET ID_CONTAS_PARCELAS = (SELECT MAX(ID) FROM CONTAS_PARCELAS)
                 WHERE ISNULL(ID_CONTAS_PARCELAS, 0) < (SELECT ISNULL(MAX(ID), 0) FROM CONTAS_PARCELAS)
                """);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao atualizar AUTO_INC.ID_CONTAS_PARCELAS");
        }
    }

    private static async Task<int> NextIdAsync(SqlConnection conexao, SqlTransaction tx, string tabela)
    {
        return await conexao.ExecuteScalarAsync<int>(
            $"SELECT ISNULL(MAX(ID), 0) + 1 FROM {tabela} WITH (UPDLOCK, HOLDLOCK)",
            transaction: tx);
    }

    private static Dictionary<string, object?> ResultadoParcela(int contaId, int idClick, string acao) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["conta_id"] = contaId,
            ["id_click"] = idClick,
            ["acao"] = acao
        };

    private static int GetDynamicInt(object? row, string key)
    {
        var dict = JsonRowHelper.ToLowerDictionary(row);

        if (!dict.TryGetValue(key, out var value) || value is null)
            return 0;

        return Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private static List<JsonElement> ReadArray(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetProperty(root, name, out var el) || el.ValueKind != JsonValueKind.Array)
                continue;
            return el.EnumerateArray().ToList();
        }

        return [];
    }

    private static int ReadInt(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetProperty(root, name, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n))
                return n;
            if (int.TryParse(el.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out n))
                return n;
        }

        return 0;
    }

    private static decimal? ReadDecimal(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetProperty(root, name, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d))
                return d;

            var raw = el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
            raw = raw?.Trim();
            if (string.IsNullOrEmpty(raw))
                continue;
            if (decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out d))
                return d;
            var br = raw.Replace(".", "").Replace(",", ".");
            if (decimal.TryParse(br, NumberStyles.Any, CultureInfo.InvariantCulture, out d))
                return d;
        }

        return null;
    }

    private static string? ReadString(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetProperty(root, name, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;
            var s = el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
            s = s?.Trim();
            if (!string.IsNullOrEmpty(s))
                return s;
        }

        return null;
    }

    private static DateTime? ReadDate(JsonElement root, params string[] names)
    {
        var s = ReadString(root, names);
        if (string.IsNullOrEmpty(s))
            return null;
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
            return dt.Date;
        if (DateTime.TryParse(s, out dt))
            return dt.Date;
        return null;
    }

    private static bool ReadBool(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (!TryGetProperty(root, name, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;
            if (el.ValueKind is JsonValueKind.True)
                return true;
            if (el.ValueKind is JsonValueKind.False)
                return false;
            var s = (el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString())?.Trim();
            if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)
                || s is "1" or "S" or "s")
                return true;
        }

        return false;
    }

    private static bool TryGetProperty(JsonElement root, string name, out JsonElement el)
    {
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                el = prop.Value;
                return true;
            }
        }

        el = default;
        return false;
    }

    private static string? Trunc(string? value, int max)
    {
        if (string.IsNullOrEmpty(value))
            return value;
        return value.Length <= max ? value : value[..max];
    }

    private sealed class ColumnCache
    {
        private readonly SqlConnection _conexao;
        private readonly Dictionary<string, Dictionary<string, string>> _tipos = new(StringComparer.OrdinalIgnoreCase);

        public ColumnCache(SqlConnection conexao) => _conexao = conexao;

        public async Task LoadAsync(params string[] tabelas)
        {
            foreach (var tabela in tabelas)
            {
                var rows = await _conexao.QueryAsync<(string COLUMN_NAME, string DATA_TYPE)>(
                    """
                    SELECT COLUMN_NAME, DATA_TYPE
                    FROM INFORMATION_SCHEMA.COLUMNS
                    WHERE TABLE_NAME = @tabela
                    """,
                    new { tabela });

                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                    map[row.COLUMN_NAME] = row.DATA_TYPE;
                _tipos[tabela] = map;
            }
        }

        public bool Existe(string tabela, string coluna) =>
            _tipos.TryGetValue(tabela, out var map) && map.ContainsKey(coluna);

        public bool EhBit(string tabela, string coluna) =>
            _tipos.TryGetValue(tabela, out var map)
            && map.TryGetValue(coluna, out var tipo)
            && tipo.Equals("bit", StringComparison.OrdinalIgnoreCase);
    }
}
