using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Transactions;
using Business.Repository;
using log4net;

namespace PowerWeb.Api
{

    /// <summary>
    /// Classe utilizzata per esporre tramite web api la procedura di elaborazione
    /// </summary>
    public class ElaborateController : GenericApi
    {

        private static readonly ILog _log = LogManager.GetLogger(typeof(Domain.Reg));

        /// <summary>
        /// Il nome del file utilizzato per effettuare i controlli di esecuzione esclusiva della web api
        /// </summary>
        private const string ExclusiveAccessFileName = "apiLock.tmp";

        #region Protected Methods

        /// <summary>
        /// Esegue l'operazione di elaborate con i parametri specificati nella classe padre
        /// </summary>
        protected override void ExecuteOperation()
        {
            _log.Info("INIZIO ELABORAZIONE SCHEDULATA");
            if (!RepoManager.ParamRepo.GetAll().First().Elaborate_Semaforo)
            {
                // calcolo del percorso di files input
                string filesInputPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Common.Properties.Settings.Default.Files_Input_Path.Replace("~", "").Replace("\\", ""));

                // calcolo del nome del file utilizzato per l'esecuzione esclusiva delle operazioni
                string exclusiveAccessFilePath = Path.Combine(filesInputPath, ExclusiveAccessFileName);

                // si procede all'elaborazione solamente se il file non esiete
                if (!File.Exists(exclusiveAccessFilePath))
                {
                    // si parte da un context pulito: le entità già caricate in questa richiesta
                    // (utente api, parametri, ...) non devono finire nei salvataggi dell'elaborate
                    DetachAllTrackedEntities();

                    // calcolo delle registrazioni da processare in elaborazione prendendo tutto ciò che cade nel periodo passato come parametro
                    List<Domain.Reg> regs = RepoManager.RegRepo.Find(r => r.Registrazione_Data_Ora_Fis_Reg >= From && r.Registrazione_Data_Ora_Fis_Reg <= To, true).ToList();

                    // si procede ad elaborare solamente se sono presenti delle registrazioni
                    if (regs.Any())
                    {
                        bool committed = false;

                        try
                        {
                            // transazione unica attorno a tutto l'elaborate: i BeginWork/CommitWork interni (stesso isolamento,
                            // TransactionScopeOption.Required) si agganciano a questa, quindi su DB resta tutto o niente.
                            var options = new TransactionOptions
                            {
                                IsolationLevel = System.Transactions.IsolationLevel.RepeatableRead,
                                Timeout = TransactionManager.MaximumTimeout
                            };

                            using (var scope = new TransactionScope(TransactionScopeOption.Required, options))
                            {
                                List<KeyValuePair<string, string>> elabErrors = RepoManager.RegRepo.Elaborate(regs, From, To, true, true);
                                Errors.AddRange(elabErrors);

                                // l'elaborate segnala con "RollbackWork" i passi falliti: in quel caso non si conferma nulla
                                if (elabErrors.Any(err => err.Value == "RollbackWork"))
                                    _log.Error("Elaborate schedulato con errori di scrittura: transazione annullata");
                                else
                                    scope.Complete();
                            }

                            committed = !Errors.Any(err => err.Value == "RollbackWork");
                        }
                        catch (Exception e)
                        {
                            _log.Error(String.Format("Errore elaborate schedulato con exception {0} ", e.Message));
                        }

                        if (committed)
                            Errors.Add(new KeyValuePair<string, string>("Elaborate", "Elaborazione eseguita con successo"));
                        else
                            Errors.Add(new KeyValuePair<string, string>("Elaborate", "Elaborazione annullata: nessuna modifica salvata"));

                    }
                    else
                    {
                        Errors.Add(new KeyValuePair<string, string>("Regs", String.Format("Nessuna registrazione presente nel periodo (from: {0}; to: {1})", From, To)));
                    }
                }
                else 
                {
                    _log.Warn(String.Format("Elaborate schedulato bloccato, altra Web API in corso"));
                    Errors.Add(new KeyValuePair<string, string>("Import", "E' indicata un'altra web api in esecuzione"));
                }
            }
            else
            {
                _log.Warn(String.Format("Elaborate schedulato bloccato a causa del semaforo"));
                Errors.Add(new KeyValuePair<string, string>("Elaborate", "Elaborazione bloccata causa semaforo attivo"));
            }

            _log.Info("TERMINE ELABORAZIONE SCHEDULATA");
        }

        #endregion

        #region Private Methods

        /// <summary>
        /// Stacca dal context condiviso della richiesta tutte le entità tracciate (anche quelle Unchanged).
        /// </summary>
        private static void DetachAllTrackedEntities()
        {
            DbContext context = RepoManager.RegRepo.Context;
            bool autoDetect = context.Configuration.AutoDetectChangesEnabled;

            try
            {
                context.Configuration.AutoDetectChangesEnabled = false;

                foreach (var entry in context.ChangeTracker.Entries().ToList())
                    entry.State = EntityState.Detached;
            }
            finally
            {
                context.Configuration.AutoDetectChangesEnabled = autoDetect;
            }
        }

        #endregion

    }

}