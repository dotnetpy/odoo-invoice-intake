using System.Globalization;
using InvoiceDrop.Core;
using InvoiceDrop.Core.Extraction;
using InvoiceDrop.Core.Library;
using InvoiceDrop.Core.Processing;
using InvoiceDrop.Core.Reading;
using InvoiceDrop.Core.Validation;

namespace InvoiceDrop.Web.Services;

/// <summary>The interface texts, in European Portuguese.</summary>
public static class Texts
{
    public static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("pt-PT");

    public static string Status(InvoiceStatus status) => status switch
    {
        InvoiceStatus.Queued => "Na fila",
        InvoiceStatus.Processing => "A ler",
        InvoiceStatus.Posted => "Lançada",
        InvoiceStatus.NeedsReview => "Por rever",
        InvoiceStatus.Duplicate => "Duplicada",
        InvoiceStatus.Discarded => "Descartada",
        _ => status.ToString(),
    };

    /// <summary>The reason in plain words, and what to do next.</summary>
    public static (string Reason, string NextStep) Reason(ReviewReason reason) => reason switch
    {
        ReviewReason.Unreadable => ("Não foi possível ler o documento.", "Envie uma digitalização ou fotografia mais nítida."),
        ReviewReason.MissingSupplier => ("Falta o nome do fornecedor, que ainda não existe no Odoo.", "Em Rever, escreva o nome do fornecedor e envie."),
        ReviewReason.InvalidSupplierNif => ("O NIF do fornecedor não é válido ou não foi encontrado.", "Em Rever, corrija o NIF com o do documento."),
        ReviewReason.InvalidBuyerNif => ("O NIF do adquirente não é válido.", "Confira se a fatura foi emitida à empresa e corrija o NIF em Rever."),
        ReviewReason.MissingDate => ("Falta a data da fatura.", "Em Rever, escreva a data do documento."),
        ReviewReason.DateInFuture => ("A data da fatura está no futuro.", "Em Rever, corrija a data com a do documento."),
        ReviewReason.DateTooOld => ("A fatura é demasiado antiga.", "Confirme se ainda deve ser lançada; se não, descarte-a."),
        ReviewReason.MissingTotal => ("Falta o total da fatura.", "Em Rever, escreva o total do documento."),
        ReviewReason.MissingVat => ("Faltam as linhas de IVA.", "Em Rever, preencha as linhas de IVA do documento."),
        ReviewReason.UnknownVatRate => ("Há uma taxa de IVA sem imposto correspondente no Odoo.", "Corrija a taxa em Rever; se estiver certa, peça ao administrador para rever o mapa de impostos."),
        ReviewReason.TotalsMismatch => ("A soma das bases e do IVA não bate com o total.", "Em Rever, corrija as bases, o IVA ou o total com os do documento."),
        ReviewReason.ConflictingValues => ("As leituras deram valores diferentes.", "Em Rever, escolha o valor certo dos campos assinalados."),
        ReviewReason.ForeignCurrency => ("A fatura não está em euros.", "Lance-a manualmente no Odoo."),
        ReviewReason.ForeignVatCharged => ("Um fornecedor estrangeiro cobrou IVA.", "Confirme o tratamento com a contabilidade."),
        ReviewReason.WaitedTooLong => ("Um serviço de leitura ficou indisponível tempo demais.", "Reprocesse mais tarde."),
        ReviewReason.RepeatedFailures => ("O mesmo erro temporário repetiu-se várias vezes.", "Reprocesse mais tarde."),
        ReviewReason.AccountingRejected => ("O Odoo recusou o rascunho.", "Corrija os dados em Rever; se estiverem certos, avise o administrador."),
        ReviewReason.AccountingUnauthorized => ("O Odoo recusou o acesso.", "Peça ao administrador para rever a chave do Odoo."),
        ReviewReason.AccountingNotConfigured => ("A ligação ao Odoo não está configurada.", "Peça ao administrador para configurar o Odoo."),
        ReviewReason.TaxSetupMismatch => ("Os impostos configurados não coincidem com os do Odoo.", "Peça ao administrador para rever o mapa de impostos."),
        ReviewReason.DryRun => ("Modo de simulação: o rascunho foi preparado mas não foi gravado no Odoo.", "Nada a fazer até o modo real ser ativado."),
        ReviewReason.ProcessingFailed => ("O processamento falhou por um motivo inesperado.", "Reprocesse; se repetir, avise o administrador."),
        _ => (reason.ToString(), "Reveja a fatura."),
    };

    /// <summary>A short name for the reason, for lists and counts.</summary>
    public static string ReasonLabel(ReviewReason reason) => reason switch
    {
        ReviewReason.Unreadable => "Ilegível",
        ReviewReason.MissingSupplier => "Sem fornecedor",
        ReviewReason.InvalidSupplierNif => "NIF do fornecedor inválido",
        ReviewReason.InvalidBuyerNif => "NIF do adquirente inválido",
        ReviewReason.MissingDate => "Sem data",
        ReviewReason.DateInFuture => "Data no futuro",
        ReviewReason.DateTooOld => "Fatura antiga",
        ReviewReason.MissingTotal => "Sem total",
        ReviewReason.MissingVat => "Sem linhas de IVA",
        ReviewReason.UnknownVatRate => "Taxa de IVA sem imposto",
        ReviewReason.TotalsMismatch => "Totais não batem",
        ReviewReason.ConflictingValues => "Leituras diferentes",
        ReviewReason.ForeignCurrency => "Moeda estrangeira",
        ReviewReason.ForeignVatCharged => "IVA estrangeiro cobrado",
        ReviewReason.WaitedTooLong => "Espera longa demais",
        ReviewReason.RepeatedFailures => "Falhas repetidas",
        ReviewReason.AccountingRejected => "Recusada pelo Odoo",
        ReviewReason.AccountingUnauthorized => "Odoo sem acesso",
        ReviewReason.AccountingNotConfigured => "Odoo por configurar",
        ReviewReason.TaxSetupMismatch => "Impostos por acertar",
        ReviewReason.DryRun => "Simulação",
        ReviewReason.ProcessingFailed => "Erro inesperado",
        _ => reason.ToString(),
    };

    public static string Group(ReportGroup group) => group switch
    {
        ReportGroup.Received => "Recebidas",
        ReportGroup.Posted => "Lançadas",
        ReportGroup.Review => "Por rever",
        ReportGroup.Duplicate => "Duplicadas",
        ReportGroup.Waiting => "Em espera",
        ReportGroup.Discarded => "Descartadas",
        _ => group.ToString(),
    };

    /// <summary>Why a typed value cannot be used, and how to write it.</summary>
    public static string FieldError(string code) => code switch
    {
        CorrectionParser.Codes.Required => "Este campo não pode ficar vazio.",
        CorrectionParser.Codes.TooLong => "Texto demasiado longo (máximo 200 caracteres).",
        CorrectionParser.Codes.InvalidDate => "Data inválida. Use o calendário ou o formato aaaa-mm-dd.",
        CorrectionParser.Codes.InvalidAmount => "Valor inválido. Escreva um valor positivo, como 123,45.",
        CorrectionParser.Codes.InvalidCurrency => "Use o código de 3 letras, como EUR.",
        CorrectionParser.Codes.InvalidRate => "Taxa inválida. Escreva uma percentagem entre 0 e 100.",
        CorrectionParser.Codes.InvalidChoice => "Escolha bens ou serviços.",
        _ => "Valor inválido.",
    };

    public static string Supply(SupplyType supply) => supply switch
    {
        SupplyType.Goods => "Bens",
        SupplyType.Services => "Serviços",
        _ => supply.ToString(),
    };

    public static string Field(InvoiceField field) => FieldNames.Of(field);

    public static string Source(ExtractionSource source) => source switch
    {
        ExtractionSource.Qr => "QR AT",
        ExtractionSource.DocumentIntelligence => "Document Intelligence",
        ExtractionSource.Gemini => "Gemini",
        ExtractionSource.Groq => "Groq",
        ExtractionSource.Manual => "Correção manual",
        _ => source.ToString(),
    };

    public static string Attempt(LayerAttempt attempt) => attempt.Result switch
    {
        AttemptResult.Used => "usada",
        AttemptResult.Reused => "reaproveitada",
        AttemptResult.NotConclusive => "inconclusiva",
        AttemptResult.Failed => attempt.Failure switch
        {
            ReadFailure.RateLimited => "limite de pedidos",
            ReadFailure.QuotaExhausted => "quota esgotada",
            ReadFailure.Unavailable => "indisponível",
            ReadFailure.Rejected => "recusada",
            _ => "falhou",
        },
        _ => attempt.Result.ToString(),
    };

    public static string Money(decimal? value) => value is { } v ? v.ToString("#,##0.00 €", Culture) : "";

    /// <summary>Turns decimal points between digits into commas: the API sends invariant numbers.</summary>
    public static string DecimalCommas(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var chars = text.ToCharArray();
        for (var i = 1; i < chars.Length - 1; i++)
        {
            if (chars[i] == '.' && char.IsAsciiDigit(chars[i - 1]) && char.IsAsciiDigit(chars[i + 1]))
            {
                chars[i] = ',';
            }
        }

        return new string(chars);
    }

    public static string Date(DateOnly? value) => value is { } v ? v.ToString("dd/MM/yyyy", Culture) : "";

    public static string Time(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, BusinessClock.DisplayZone).ToString("dd/MM/yyyy HH:mm", Culture);

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => string.Create(Culture, $"{bytes / 1024d:0} KB"),
        _ => string.Create(Culture, $"{bytes / 1024d / 1024d:0.0} MB"),
    };

    public static string Count(int count, string one, string many) =>
        count == 1 ? $"1 {one}" : $"{count.ToString(Culture)} {many}";

    /// <summary>The message for an API error code.</summary>
    public static string Error(string code) => code switch
    {
        "unauthorized" => "A sessão expirou. Inicie sessão de novo.",
        "forbidden" => "Não tem permissão para esta ação. Peça ao administrador o papel necessário.",
        "offline" => "Não foi possível contactar o servidor. Verifique a ligação e tente de novo.",
        "too_large" => "O ficheiro tem mais de 20 MB. Reduza-o ou digitalize com menos resolução.",
        "unsupported_type" => "Tipo de ficheiro não suportado. Guarde-o como PDF, JPEG, PNG ou WebP e carregue de novo.",
        "empty" => "O ficheiro está vazio. Escolha o ficheiro de novo.",
        "unknown_folder" or "not_found" => "O item já não existe. Atualize a página.",
        "not_allowed" => "Esta ação não é possível no estado atual. Atualize a página para ver o estado.",
        "changed" => "O item foi alterado entretanto. Atualize a página e tente de novo.",
        "invalid" => "O nome não é válido. Use até 120 caracteres, sem / nem \\.",
        "not_empty" => "A pasta não está vazia. Mova ou descarte primeiro o que tem dentro.",
        "invalid_period" => "O período não é válido. Escolha outro período.",
        _ => "Ocorreu um erro inesperado. Tente de novo; se repetir, avise o administrador.",
    };
}
