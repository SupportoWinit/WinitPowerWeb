using Business;
using Business.ExternalImport;
using Business.Repository;
using log4net;
using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.Linq;

namespace PowerWeb.Api
{

    /// <summary>
    /// Web api per l'importazione da remoto delle timbrature (scaricamento dal server esterno + import dei file txt).
    /// Riproduce esattamente il comportamento del pulsante "Import da server" della pagina di elaborazione:
    /// l'elaborazione delle timbrature importate è eseguita da <c>RegRepository.Import</c>, per periodi e con salvataggio.
    /// A differenza di <see cref="ImportController"/> NON viene lanciato un secondo elaborate sul mese corrente
    /// (con date non valorizzate e senza salvataggio), che era la causa della perdita del cantiere su alcune timbrature.
    /// Chiamata: GET api/ImportRemote
    /// </summary>
    public class ImportRemoteController : GenericApi
    {

        /// <summary>
        /// Il nome del file utilizzato per effettuare i controlli di esecuzione esclusiva della web api
        /// </summary>
        private const string ExclusiveAccessFileName = "apiLock.tmp";

        private static readonly ILog _log = LogManager.GetLogger(typeof(Domain.Reg));

        #region Protected Methods

        /// <summary>
        /// Esegue l'operazione di import da remoto oggetto della API.
        /// </summary>
        protected override void ExecuteOperation()
        {
            _log.Info("INIZIO IMPORT REMOTO SCHEDULATO");

            // stesso semaforo usato dall'elaborazione/import da interfaccia
            if (!RepoManager.ParamRepo.IsElaborationReady())
            {
                _log.Warn("Import remoto schedulato bloccato a causa del semaforo");
                Errors.Add(new KeyValuePair<string, string>("Import", "Importazione bloccata causa semaforo attivo"));
                return;
            }

            // calcolo del percorso di files input
            string filesInputPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Common.Properties.Settings.Default.Files_Input_Path.Replace("~", "").Replace("\\", ""));

            // calcolo del nome del file utilizzato per l'esecuzione esclusiva delle operazioni
            string exclusiveAccessFilePath = Path.Combine(filesInputPath, ExclusiveAccessFileName);

            if (File.Exists(exclusiveAccessFilePath))
            {
                _log.Warn("Import remoto schedulato bloccato, altra Web API in corso");
                Errors.Add(new KeyValuePair<string, string>("Import", "E' indicata un'altra web api in esecuzione"));
                return;
            }

            // file di lock della api + semaforo, così né altre api né l'interfaccia partono in parallelo
            File.Create(exclusiveAccessFilePath).Dispose();
            bool semaphoreLocked = RepoManager.ParamRepo.LockElaboration();

            try
            {
                // si parte da un context pulito: le entità già caricate in questa richiesta
                // (utente api, parametri, ...) non devono finire nei salvataggi dell'import/elaborate
                DetachAllTrackedEntities();

                // vengono richieste le timbrature al server esterno e creati i relativi txt
                try
                {
                    ExternalImportManager.GetFromRemoteSource();
                }
                catch (Exception ex)
                {
                    _log.ErrorFormat("Errori durante l'import da server esterno : {0}", ex.Message);
                    Errors.Add(new KeyValuePair<string, string>("Import", String.Format("Errore durante lo scaricamento dal server esterno: {0}", ex.Message)));
                }

                // calcolo dell'elenco dei file da importare (flag fittizio richiesto dal metodo)
                bool hasFilesToImport;
                bool importaSospese = RepoManager.ParamRepo.ParametersRow.ImportaFileTimbratureSospese;
                List<string> filesToImportList = BusinessService.CalcolaFilesRegDaImportare(filesInputPath, out hasFilesToImport, importaSospese);

                if (!filesToImportList.Any())
                {
                    Errors.Add(new KeyValuePair<string, string>("Import", String.Format("Nessun file da importare nella cartella {0}", filesInputPath)));
                    return;
                }

                List<string> regNoGpsToImport = BusinessService.GetRegsNoGpsFromFiles(filesToImportList);
                List<string> regGpsToImport = BusinessService.GetRegsGpsFromFiles(filesToImportList);

                if (!regNoGpsToImport.Any() && !regGpsToImport.Any())
                {
                    Errors.Add(new KeyValuePair<string, string>("Import", "Nessuna timbratura da importare"));
                    return;
                }

                // l'import gestisce già: associazione pru/fru (collaboratore e cantiere), controllo duplicati,
                // inserimento, backup dei file, file delle sospese, tabella messaggi ed elaborazione salvata per periodi
                List<KeyValuePair<string, string>> importErrors = RepoManager.RegRepo.Import(regNoGpsToImport.ToArray(), regGpsToImport.ToArray(), filesToImportList);

                // le entità rimaste in memoria dall'import non devono essere salvate da chiamate successive sullo stesso context
                DetachAllTrackedEntities();

                Errors.AddRange(importErrors);

                if (importErrors.Any())
                    Errors.Add(new KeyValuePair<string, string>("Import", "Importazione terminata con segnalazioni"));
                else
                    Errors.Add(new KeyValuePair<string, string>("Import", "Importazione eseguita con successo"));
            }
            catch (Exception ex)
            {
                _log.Error(String.Format("Errore import remoto schedulato con exception {0} ", ex), ex);
                Errors.Add(new KeyValuePair<string, string>("Import", String.Format("Eccezione nell'esecuzione della web api: {0} - {1}", ex.GetType(), ex.Message)));
            }
            finally
            {
                if (semaphoreLocked)
                    RepoManager.ParamRepo.UnLockElaboration();

                File.Delete(exclusiveAccessFilePath);

                _log.Info("TERMINE IMPORT REMOTO SCHEDULATO");
            }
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
