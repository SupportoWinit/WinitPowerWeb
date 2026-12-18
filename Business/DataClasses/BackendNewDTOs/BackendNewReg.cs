using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Business.DataClasses.BackendNewDTOs
{
    public class BackendNewReg
    {
        public int Id { get; set; }

        [JsonProperty("idAcquisizione")]
        public int acquisizioneId { get; set; }

        [JsonProperty("matricola")]
        public string CodiceFru { get; set; }

        [JsonProperty("DataRegistrazione")]
        public DateTime DataRegistrazione { get; set; }

        [JsonProperty("Codice Letto")]
        public string ValoreTimbratura { get; set; }

        [JsonProperty("Latitudine", NullValueHandling = NullValueHandling.Ignore)]
        public double Latitudine { get; set; }

        [JsonProperty("Longitudine", NullValueHandling = NullValueHandling.Ignore)]
        public double Longitudine { get; set; }

        [JsonProperty("Note", NullValueHandling = NullValueHandling.Ignore)]
        public string Note { get; set; }

        [JsonProperty("verso")]
        public string verso { get; set; }
    }

    public class IdsResponse
    {
        [JsonPropertyName("ids")]
        public List<int> Ids { get; set; }
    }
}
