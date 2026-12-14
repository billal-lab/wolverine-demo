using System.Linq.Expressions;
using WolverineDemo.Search;

namespace WolverineDemo;

// =====================================================================================
// Ce qui rend un dossier trouvable. C'est le SEUL code à écrire par module :
// "quels champs, pour quelle vue". Tout le reste (écriture, requête, reconstruction) est générique.
// =====================================================================================

/// <summary>Module Dossiers : référence + bénéficiaire (+ note visible seulement du mandataire).</summary>
public sealed class DossierSearchContributor : SearchContributor<Dossier>
{
    public override string Source => "dossier";
    public override int Version => 1;

    protected override Expression<Func<Dossier, Guid>> Id => d => d.Id;
    protected override string TenantOf(Dossier d) => d.TenantId;

    protected override IEnumerable<SearchContribution> Contribute(Dossier d)
    {
        string?[] common = [d.Reference, d.Beneficiary.FirstName, d.Beneficiary.LastName, d.Beneficiary.Email, d.Beneficiary.City];

        yield return new SearchContribution("dossier", d.Id, SearchViews.Installateur, common);

        // La vue mandataire voit en plus sa note interne : elle n'est PAS indexée pour l'installateur.
        yield return new SearchContribution("dossier", d.Id, SearchViews.Mandataire, [.. common, d.MandataireNote]);
    }
}

/// <summary>Module Quotes : le numéro de devis rend le DOSSIER trouvable, sans toucher aux tables du module Dossiers.</summary>
public sealed class QuoteSearchContributor : SearchContributor<Quote>
{
    public override string Source => "quotes";
    public override int Version => 1;

    protected override Expression<Func<Quote, Guid>> Id => q => q.Id;
    protected override string TenantOf(Quote q) => q.TenantId;

    protected override IEnumerable<SearchContribution> Contribute(Quote q) =>
        SearchViews.All.Select(view => new SearchContribution("dossier", q.DossierId, view, [q.Number]));
}
