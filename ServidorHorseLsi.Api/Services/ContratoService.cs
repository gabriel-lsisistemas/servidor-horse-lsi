using System.Globalization;
using System.Text.Json;
using Dapper;
using ServidorHorseLsi.Api.Infrastructure;

namespace ServidorHorseLsi.Api.Services;

public interface IContratoService
{
    Task<Dictionary<string, object?>> AtualizaDoCobraAsync(JsonDocument? body, CancellationToken cancellationToken = default);
    Task<Dictionary<string, object?>> CriaDoCobraAsync(JsonDocument? body, CancellationToken cancellationToken = default);
}

public sealed class ContratoService : IContratoService
{
    private readonly ISqlConnectionFactory _connections;
    private readonly IClienteService _clientes;
    private readonly ILogger<ContratoService> _logger;

    public ContratoService(
        ISqlConnectionFactory connections,
        IClienteService clientes,
        ILogger<ContratoService> logger)
    {
        _connections = connections;
        _clientes = clientes;
        _logger = logger;
    }

    public async Task<Dictionary<string, object?>> CriaDoCobraAsync(
        JsonDocument? body,
        CancellationToken cancellationToken = default)
    {
        if (body is null)
            return JsonRowHelper.StatusObject("2", "Body JSON obrigatorio.");

        var root = body.RootElement;
        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            root = dataEl;

        var idOriginal = ReadInt(root, "ID_ORIGINAL", "contrato_cliente_id", "id_cobra");
        if (idOriginal <= 0)
            return JsonRowHelper.StatusObject("2", "contrato_cliente_id e obrigatorio.");

        await using var conexao = _connections.CreateGestor();
        await conexao.OpenWithLabelAsync("Gestor", "GESTOR", cancellationToken);

        // Idempotente: se ja existe contrato com ID_ORIGINAL, devolve o id_click
        var existente = await conexao.ExecuteScalarAsync<int?>(
            "SELECT TOP 1 ID FROM CONTRATOS WHERE ID_ORIGINAL = @idOriginal ORDER BY ID DESC",
            new { idOriginal });

        if (existente is > 0)
        {
            var idClienteExistente = await conexao.ExecuteScalarAsync<int?>(
                "SELECT ID_CLIENTE FROM CONTRATOS WHERE ID = @id",
                new { id = existente.Value });

            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["status"] = "1",
                ["erro"] = "Contrato ja existia no Click (ID_ORIGINAL).",
                ["operacao"] = "existente",
                ["id_click"] = existente.Value,
                ["id_click_cliente"] = idClienteExistente
            };
        }

        var idCliente = await ResolverIdClienteAsync(root, cancellationToken);
        if (idCliente <= 0)
            return JsonRowHelper.StatusObject("2", "Nao foi possivel resolver/criar o cliente no Click (cpf_cnpj ou id_click_cliente).");

        var clienteExiste = await conexao.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM CLIENTE WHERE ID = @idCliente",
            new { idCliente });
        if (clienteExiste == 0)
            return JsonRowHelper.StatusObject("2", $"Cliente ID {idCliente} nao encontrado no Click.");

        var idTipoContrato = ReadInt(root, "ID_TIPO_CONTRATO", "id_tipo_contrato", "id_click_plano");
        if (idTipoContrato > 0)
        {
            var tipoExiste = await conexao.ExecuteScalarAsync<int>(
                "SELECT COUNT(1) FROM TIPO_CONTRATO WHERE ID = @idTipo",
                new { idTipo = idTipoContrato });
            if (tipoExiste == 0)
            {
                return JsonRowHelper.StatusObject(
                    "2",
                    $"ID_TIPO_CONTRATO {idTipoContrato} nao existe em TIPO_CONTRATO no Click.");
            }
        }

        var idNovo = await conexao.ExecuteScalarAsync<int>(
            "SELECT ISNULL(MAX(ID), 0) + 1 FROM CONTRATOS WITH (UPDLOCK, HOLDLOCK)");

        var metaColunas = (await conexao.QueryAsync<(string COLUMN_NAME, string? DATA_TYPE, int? CHARACTER_MAXIMUM_LENGTH)>(
            """
            SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH
            FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_NAME = 'CONTRATOS'
            """)).ToList();

        var colunasExistentes = metaColunas
            .Select(c => c.COLUMN_NAME)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var tamanhoTexto = metaColunas
            .Where(c => c.CHARACTER_MAXIMUM_LENGTH is > 0)
            .ToDictionary(
                c => c.COLUMN_NAME,
                c => c.CHARACTER_MAXIMUM_LENGTH!.Value,
                StringComparer.OrdinalIgnoreCase);

        var cols = new List<string>();
        var vals = new List<string>();
        var param = new DynamicParameters();

        void AddCol(string column, object? value)
        {
            if (!colunasExistentes.Contains(column))
                return;

            if (value is string texto && tamanhoTexto.TryGetValue(column, out var maxLen) && maxLen > 0
                && texto.Length > maxLen)
            {
                _logger.LogWarning(
                    "Contrato cria: truncando {Coluna} de {Len} para {Max} chars (Click).",
                    column,
                    texto.Length,
                    maxLen);
                value = texto[..maxLen];
            }

            cols.Add(column);
            var p = "p_" + column;
            vals.Add("@" + p);
            param.Add(p, value);
        }

        AddCol("ID", idNovo);
        AddCol("ID_ORIGINAL", idOriginal);
        AddCol("ID_CLIENTE", idCliente);
        if (idTipoContrato > 0)
            AddCol("ID_TIPO_CONTRATO", idTipoContrato);

        var idStatus = ReadInt(root, "ID_STATUS_CONTRATO", "status_contrato_id");
        if (idStatus > 0)
            AddCol("ID_STATUS_CONTRATO", idStatus);

        AddCol("DATA_CADASTRO", DateTime.Now);

        var dataValidade = ReadDate(root, "DATA_VALIDADE", "data_final", "data_validade_local");
        if (dataValidade is not null)
            AddCol("DATA_VALIDADE", dataValidade.Value);

        var primeiroVenc = ReadDate(root, "PRIMEIRO_VENCIMENTO", "data_inicial");
        if (primeiroVenc is not null)
            AddCol("PRIMEIRO_VENCIMENTO", primeiroVenc.Value);

        var qtdeMeses = ReadInt(root, "QTDE_MESES", "qtde_meses", "qtd_meses");
        if (qtdeMeses > 0)
            AddCol("QTDE_MESES", qtdeMeses);

        var valorContrato = ReadDecimal(root, "VALOR_CONTRATO", "total_contrato");
        if (valorContrato is not null)
        {
            AddCol("VALOR_CONTRATO", valorContrato.Value);
            AddCol("valor_receber", valorContrato.Value);
        }

        var valorLicenca = ReadDecimal(root, "VALOR_LICENCA", "total_plano");
        if (valorLicenca is not null)
            AddCol("VALOR_LICENCA", valorLicenca.Value);

        AddCol("OBS", ReadString(root, "OBS", "observacao") ?? "");
        AddCol("LOCAL_INSTALACAO", ReadString(root, "LOCAL_INSTALACAO", "descricao_instalacao") ?? "");

        var idLocal = ReadInt(root, "ID_LOCAL_INSTALACAO", "local_instalacao_id");
        if (idLocal > 0)
            AddCol("ID_LOCAL_INSTALACAO", idLocal);

        AddCol("QTDE_PDV", ReadDecimal(root, "QTDE_PDV", "qtd_pdv") ?? 0);
        AddCol("QTDE_USUARIOS", ReadDecimal(root, "QTDE_USUARIOS", "qtd_usuarios") ?? 0);
        AddCol("QTDE_BALCAO", ReadDecimal(root, "QTDE_BALCAO", "qtd_balcao") ?? 0);
        AddCol("QTD_PDV_AD", ReadDecimal(root, "QTD_PDV_AD", "qtd_pdv_ad") ?? 0);
        AddCol("QTD_USUARIOS_AD", ReadDecimal(root, "QTD_USUARIOS_AD", "qtd_usuarios_ad") ?? 0);
        AddCol("QTD_BALCAO_AD", ReadDecimal(root, "QTD_BALCAO_AD", "qtd_balcao_ad") ?? 0);

        var idModalidade = ReadInt(root, "ID_MODALIDADE_PLANO", "forma_pagamento_id");
        if (idModalidade > 0)
            AddCol("ID_MODALIDADE_PLANO", idModalidade);

        // char(1) no Click — evita "String or binary data would be truncated"
        var ativo = (ReadString(root, "ATIVO", "ativo") ?? "S").Trim();
        AddCol("ATIVO", ativo.Length > 0 ? ativo[..1].ToUpperInvariant() : "S");
        var assinado = (ReadString(root, "contrato_assinado") ?? "N").Trim();
        AddCol("contrato_assinado", assinado.Length > 0 ? assinado[..1].ToUpperInvariant() : "N");

        if (cols.Count == 0 || !cols.Contains("ID", StringComparer.OrdinalIgnoreCase))
            return JsonRowHelper.StatusObject("2", "Tabela CONTRATOS sem colunas esperadas para insert.");

        var sql = $"INSERT INTO CONTRATOS ({string.Join(", ", cols)}) VALUES ({string.Join(", ", vals)})";
        _logger.LogInformation("Contrato cria Click ID={Id} ID_ORIGINAL={Orig}: {Sql}", idNovo, idOriginal, sql);

        await conexao.ExecuteAsync(sql, param);

        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["status"] = "1",
            ["erro"] = "Contrato criado no Click.",
            ["operacao"] = "insert",
            ["id_click"] = idNovo,
            ["id_click_cliente"] = idCliente,
            ["contrato_cliente_id"] = idOriginal
        };
    }

    private async Task<int> ResolverIdClienteAsync(JsonElement root, CancellationToken cancellationToken)
    {
        var idClickCliente = ReadInt(root, "id_click_cliente", "ID_CLIENTE", "id_cliente");
        if (idClickCliente > 0)
            return idClickCliente;

        JsonDocument? clienteDoc = null;
        try
        {
            if (TryGetProperty(root, "cliente", out var clienteEl) && clienteEl.ValueKind == JsonValueKind.Object)
            {
                clienteDoc = JsonDocument.Parse(clienteEl.GetRawText());
            }
            else if (!string.IsNullOrWhiteSpace(ReadString(root, "cpf_cnpj", "cnpj", "documento")))
            {
                // Campos de cliente no mesmo nivel do contrato
                clienteDoc = JsonDocument.Parse(root.GetRawText());
            }
            else
            {
                return 0;
            }

            var cadastro = await _clientes.CadastraCnpjAsync(clienteDoc, cancellationToken);
            if (!string.Equals(Convert.ToString(cadastro.GetValueOrDefault("status")), "1", StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Falha ao cadastrar cliente no cria contrato: {Erro}",
                    cadastro.GetValueOrDefault("erro"));
                return 0;
            }

            foreach (var key in new[] { "id", "ID" })
            {
                if (cadastro.TryGetValue(key, out var idObj) && idObj is not null
                    && int.TryParse(Convert.ToString(idObj), out var id) && id > 0)
                    return id;
            }

            return 0;
        }
        finally
        {
            clienteDoc?.Dispose();
        }
    }

    public async Task<Dictionary<string, object?>> AtualizaDoCobraAsync(
        JsonDocument? body,
        CancellationToken cancellationToken = default)
    {
        if (body is null)
            return JsonRowHelper.StatusObject("2", "Body JSON obrigatorio.");

        var root = body.RootElement;
        // Alguns clients envelopam em { "data": { ... } }
        if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            root = dataEl;

        var idClick = ReadInt(root, "id_click", "ID", "id_contrato_click");
        if (idClick <= 0)
            return JsonRowHelper.StatusObject("2", "id_click do contrato (ID no Click) e obrigatorio.");

        await using var conexao = _connections.CreateGestor();
        await conexao.OpenWithLabelAsync("Gestor", "GESTOR", cancellationToken);

        var existe = await conexao.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM CONTRATOS WHERE ID = @idClick",
            new { idClick });

        if (existe == 0)
            return JsonRowHelper.StatusObject("2", $"Contrato ID {idClick} nao encontrado no Click.");

        var tamanhoTexto = (await conexao.QueryAsync<(string COLUMN_NAME, int? CHARACTER_MAXIMUM_LENGTH)>(
                """
                SELECT COLUMN_NAME, CHARACTER_MAXIMUM_LENGTH
                FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_NAME = 'CONTRATOS' AND CHARACTER_MAXIMUM_LENGTH > 0
                """))
            .ToDictionary(c => c.COLUMN_NAME, c => c.CHARACTER_MAXIMUM_LENGTH!.Value, StringComparer.OrdinalIgnoreCase);

        var sets = new List<string>();
        var param = new DynamicParameters();
        param.Add("idClick", idClick);

        // Forca gravacao mesmo quando o valor e 0 (remove adicional no Click).
        void SetDecimal(string column, params string[] names)
        {
            var value = ReadDecimal(root, names);
            if (value is null)
                return;
            var p = "p_" + column;
            sets.Add($"{column} = @{p}");
            param.Add(p, value.Value);
        }

        void SetString(string column, params string[] names)
        {
            var value = ReadString(root, names);
            if (value is null)
                return;
            if (tamanhoTexto.TryGetValue(column, out var maxLen) && value.Length > maxLen)
            {
                _logger.LogWarning(
                    "Contrato atualiza: truncando {Coluna} de {Len} para {Max} chars (Click ID={Id}).",
                    column,
                    value.Length,
                    maxLen,
                    idClick);
                value = value[..maxLen];
            }
            var p = "p_" + column;
            sets.Add($"{column} = @{p}");
            param.Add(p, value);
        }

        void SetDate(string column, params string[] names)
        {
            var value = ReadDate(root, names);
            if (value is null)
                return;
            var p = "p_" + column;
            sets.Add($"{column} = @{p}");
            param.Add(p, value.Value);
        }

        // Sempre tenta os campos de adicional primeiro (podem ser 0).
        SetDecimal("QTD_PDV_AD", "QTD_PDV_AD", "qtd_pdv_ad");
        SetDecimal("QTD_USUARIOS_AD", "QTD_USUARIOS_AD", "qtd_usuarios_ad");
        SetDecimal("QTD_BALCAO_AD", "QTD_BALCAO_AD", "qtd_balcao_ad");
        SetDecimal("QTDE_PDV", "QTDE_PDV", "qtd_pdv");
        SetDecimal("QTDE_USUARIOS", "QTDE_USUARIOS", "qtd_usuarios");
        SetDecimal("QTDE_BALCAO", "QTDE_BALCAO", "qtd_balcao");
        SetDecimal("VALOR_CONTRATO", "VALOR_CONTRATO", "total_contrato");
        SetDecimal("VALOR_LICENCA", "VALOR_LICENCA", "total_plano");
        SetDecimal("valor_receber", "valor_receber", "VALOR_CONTRATO", "total_contrato");
        SetString("OBS", "OBS", "observacao");
        SetString("LOCAL_INSTALACAO", "LOCAL_INSTALACAO", "descricao_instalacao");
        SetDate("DATA_VALIDADE", "DATA_VALIDADE", "data_final", "data_validade_local");
        SetDate("PRIMEIRO_VENCIMENTO", "PRIMEIRO_VENCIMENTO", "data_inicial");
        SetString("contrato_assinado", "contrato_assinado");

        var idTipoContrato = ReadInt(root, "ID_TIPO_CONTRATO", "id_tipo_contrato", "id_click_plano");
        if (idTipoContrato > 0)
        {
            var tipoExiste = await conexao.ExecuteScalarAsync<int>(
                "SELECT COUNT(1) FROM TIPO_CONTRATO WHERE ID = @idTipo",
                new { idTipo = idTipoContrato });

            if (tipoExiste == 0)
            {
                return JsonRowHelper.StatusObject(
                    "2",
                    $"ID_TIPO_CONTRATO {idTipoContrato} nao existe em TIPO_CONTRATO no Click.");
            }

            sets.Add("ID_TIPO_CONTRATO = @p_ID_TIPO_CONTRATO");
            param.Add("p_ID_TIPO_CONTRATO", idTipoContrato);
        }

        var temAtivo = await conexao.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_NAME = 'CONTRATOS' AND COLUMN_NAME = 'ATIVO'
            """);
        if (temAtivo > 0)
            SetString("ATIVO", "ATIVO", "ativo");

        var idOriginal = ReadInt(root, "ID_ORIGINAL", "contrato_cliente_id", "id_cobra");
        if (idOriginal > 0)
        {
            sets.Add("ID_ORIGINAL = @p_ID_ORIGINAL");
            param.Add("p_ID_ORIGINAL", idOriginal);
        }

        var idModalidadeUpd = ReadInt(root, "ID_MODALIDADE_PLANO", "forma_pagamento_id");
        if (idModalidadeUpd > 0)
        {
            var temModalidade = await conexao.ExecuteScalarAsync<int>(
                """
                SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS
                WHERE TABLE_NAME = 'CONTRATOS' AND COLUMN_NAME = 'ID_MODALIDADE_PLANO'
                """);
            if (temModalidade > 0)
            {
                sets.Add("ID_MODALIDADE_PLANO = @p_ID_MODALIDADE_PLANO");
                param.Add("p_ID_MODALIDADE_PLANO", idModalidadeUpd);
            }
        }

        if (sets.Count == 0)
            return JsonRowHelper.StatusObject("2", "Nenhum campo para atualizar no payload.");

        var sql = $"UPDATE CONTRATOS SET {string.Join(", ", sets)} WHERE ID = @idClick";
        _logger.LogInformation("Contrato atualiza Click ID={Id}: {Sql}", idClick, sql);

        var afetados = await conexao.ExecuteAsync(sql, param);
        if (afetados <= 0)
            return JsonRowHelper.StatusObject("2", "Nenhuma linha atualizada no Click.");

        var atual = await conexao.QueryFirstAsync(
            """
            SELECT ID, ID_TIPO_CONTRATO, QTDE_PDV, QTD_PDV_AD, QTDE_USUARIOS, QTD_USUARIOS_AD,
                   QTDE_BALCAO, QTD_BALCAO_AD, VALOR_CONTRATO, valor_receber, ID_ORIGINAL
            FROM CONTRATOS WHERE ID = @idClick
            """,
            new { idClick });

        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["status"] = "1",
            ["erro"] = "Contrato atualizado no Click.",
            ["id_click"] = idClick,
            ["campos"] = sets.Count,
            ["contrato"] = JsonRowHelper.ToLowerDictionary((object?)atual)
        };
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

            // pt-BR: 1.180,50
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
}
