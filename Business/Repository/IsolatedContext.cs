using System;
using System.Data.Entity.Core.EntityClient;
using System.Transactions;
using Data;

namespace Business.Repository
{
    /// <summary>
    /// Contesto EF separato da quello condiviso della request (RepoManager), da usare per i salvataggi "accessori"
    /// (parametri, cantieri GPS, tabella distanze, timesheet, utenti...).
    /// Il contesto della request è unico per tutti i repository: un suo SaveChanges salva anche le registrazioni
    /// modificate in memoria e non ancora (o mai) destinate al salvataggio. Qui invece si salva solo ciò che si
    /// aggiunge/modifica nel contesto isolato.
    /// ATTENZIONE: agli oggetti passati al contesto isolato vanno valorizzati solo campi scalari e Id,
    /// mai navigazioni verso entità del contesto della request.
    /// </summary>
    public static class IsolatedContext
    {
        /// <summary>
        /// Crea un nuovo contesto, senza proxy e lazy loading, da usare in un blocco using.
        /// </summary>
        public static PowerWebEntities Create()
        {
            var ecsbuilder = new EntityConnectionStringBuilder
            {
                Provider = "System.Data.SqlClient",
                ProviderConnectionString = PowerWebConfig.ConnectionString,
                Metadata = string.Format(@"res://*/{0}.csdl|res://*/{0}.ssdl|res://*/{0}.msl", "PowerWebModel")
            };

            var context = new PowerWebEntities(ecsbuilder.ToString());
            context.Configuration.ProxyCreationEnabled = false;
            context.Configuration.LazyLoadingEnabled = false;
            return context;
        }

        /// <summary>
        /// Esegue il lavoro su un contesto isolato e ne salva le modifiche.
        /// Il salvataggio NON partecipa all'eventuale transazione ambientale (Suppress): resta su database anche se
        /// l'operazione chiamante va in rollback ed evita la promozione a transazione distribuita (MSDTC).
        /// </summary>
        public static T Run<T>(Func<PowerWebEntities, T> work)
        {
            using (var scope = new TransactionScope(TransactionScopeOption.Suppress))
            using (var context = Create())
            {
                T result = work(context);
                context.SaveChanges();
                scope.Complete();
                return result;
            }
        }

        /// <summary>
        /// Esegue il lavoro su un contesto isolato e ne salva le modifiche (vedi <see cref="Run{T}"/>).
        /// </summary>
        public static void Run(Action<PowerWebEntities> work)
        {
            Run<object>(context =>
            {
                work(context);
                return null;
            });
        }
    }
}
