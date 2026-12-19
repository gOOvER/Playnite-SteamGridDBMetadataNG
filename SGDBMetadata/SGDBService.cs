using Newtonsoft.Json;
using Playnite.SDK;
using RestSharp;
using RestSharp.Authenticators;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;

namespace SGDBMetadata
{
    public class SgdbServiceClient
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private const string BaseUrl = "https://www.steamgriddb.com/api/v2/";

        private readonly RestClient client;
        private readonly object authLock = new object();
        private SGDBMetadataSettings settings;

        public SgdbServiceClient(SGDBMetadataSettings settings)
        {
            this.settings = settings ?? new SGDBMetadataSettings();
            client = new RestClient(BaseUrl)
            {
                Timeout = 15000,
                UserAgent = "Playnite-SteamGridDBMetadataNG/2.0.0"
            };
            UpdateAuthenticator();
        }

        public void UpdateSettings(SGDBMetadataSettings newSettings)
        {
            lock (authLock)
            {
                settings = newSettings ?? new SGDBMetadataSettings();
                UpdateAuthenticator();
            }
        }

        private void UpdateAuthenticator()
        {
            if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                client.Authenticator = new JwtAuthenticator(settings.ApiKey.Trim());
            }
            else
            {
                client.Authenticator = null;
            }
        }

        public T Execute<T>(RestRequest request) where T : new()
        {
            if (string.IsNullOrWhiteSpace(settings?.ApiKey))
            {
                logger.Debug("SteamGridDB API key is empty; skipping request.");
                return default;
            }

            request.OnBeforeDeserialization = resp => { resp.ContentType = "application/json"; };

            var fullUrl = client.BuildUri(request);
            logger.Debug($"SGDB Request: {fullUrl}");

            var response = client.Execute(request);

            // Handle HTTP 429 Too Many Requests (Rate Limiting) with Retry-After support
            if (response.StatusCode == (HttpStatusCode)429)
            {
                int waitMs = 2000;
                var retryAfter = response.Headers?.FirstOrDefault(h =>
                    string.Equals(h.Name, "Retry-After", StringComparison.OrdinalIgnoreCase))?.Value?.ToString();
                if (int.TryParse(retryAfter, out int seconds) && seconds > 0)
                {
                    waitMs = Math.Min(30000, Math.Max(1000, seconds * 1000));
                }
                logger.Warn($"SteamGridDB rate limit reached (HTTP 429). Retrying after {waitMs}ms...");
                Thread.Sleep(waitMs);
                response = client.Execute(request);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                logger.Warn("SteamGridDB API returned 401 Unauthorized. Please verify your API key in plugin settings.");
                return default;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                logger.Debug($"SteamGridDB 404 Not Found for {fullUrl}");
                return default;
            }

            if (response.ErrorException != null)
            {
                logger.Error(response.ErrorException, $"SteamGridDB request error for {fullUrl}: {response.ErrorMessage}");
                return default;
            }

            if (!response.IsSuccessful)
            {
                logger.Warn($"SteamGridDB HTTP {(int)response.StatusCode} ({response.StatusDescription}) for {fullUrl}");
                return default;
            }

            if (string.IsNullOrWhiteSpace(response.Content))
            {
                return default;
            }

            try
            {
                return JsonConvert.DeserializeObject<T>(response.Content);
            }
            catch (Exception ex)
            {
                logger.Error(ex, $"Failed to deserialize SteamGridDB response for {fullUrl}");
                return default;
            }
        }

        public ResponseModel<T> ExecutePaged<T>(RestRequest request, int? maxPagesOverride = null) where T : new()
        {
            int maxPages = maxPagesOverride ?? Math.Max(1, settings.MaxSearchPages);
            var combinedResponse = new ResponseModel<T>();
            int page = 0;

            while (page < maxPages)
            {
                request.AddOrUpdateParameter("page", page.ToString(), ParameterType.QueryString);
                var response = Execute<ResponseModel<T>>(request);

                if (response?.success != true || response.data == null || response.data.Count == 0)
                {
                    break;
                }

                combinedResponse.success = true;
                combinedResponse.data.AddRange(response.data);
                combinedResponse.total = response.total;
                combinedResponse.limit = response.limit;
                combinedResponse.page = page;

                if (response.total.HasValue && combinedResponse.data.Count >= response.total.Value)
                {
                    break;
                }

                int limit = response.limit ?? 50;
                if (response.data.Count < limit)
                {
                    break;
                }

                page++;
            }

            return combinedResponse;
        }

        public ResponseModel<SearchModel> getSGDBGames(string searchName)
        {
            if (string.IsNullOrWhiteSpace(searchName))
            {
                return new ResponseModel<SearchModel>();
            }

            logger.Debug($"getSGDBGames: {searchName}");
            var request = new RestRequest("search/autocomplete/{searchName}", Method.GET);
            request.AddUrlSegment("searchName", searchName.Trim());
            return Execute<ResponseModel<SearchModel>>(request) ?? new ResponseModel<SearchModel>();
        }

        public SearchModel getGameByAppId(string platform, string gameId)
        {
            if (string.IsNullOrEmpty(platform) || string.IsNullOrEmpty(gameId))
            {
                return null;
            }

            try
            {
                var request = new RestRequest("games/{platform}/{gameId}", Method.GET);
                request.AddUrlSegment("platform", platform);
                request.AddUrlSegment("gameId", gameId);
                var response = Execute<SingleResponseModel<SearchModel>>(request);
                if (response?.success == true && response.data != null)
                {
                    return response.data;
                }
            }
            catch (Exception ex)
            {
                logger.Warn(ex, $"Failed to get game by platform {platform} and id {gameId}");
            }

            return null;
        }

        public ResponseModel<GridModel> getSGDBGameGridByAppId(string platform, string gameId, bool paged = false)
        {
            var request = new RestRequest("grids/{platform}/{gameId}", Method.GET);
            request.AddUrlSegment("platform", platform);
            request.AddUrlSegment("gameId", gameId);
            ApplyCoverFilters(request);

            return paged ? ExecutePaged<GridModel>(request) : (Execute<ResponseModel<GridModel>>(request) ?? new ResponseModel<GridModel>());
        }

        public ResponseModel<GridModel> getSGDBGameGridCover(int gameId, bool paged = false)
        {
            var request = new RestRequest("grids/game/{id}", Method.GET);
            request.AddUrlSegment("id", gameId.ToString());
            ApplyCoverFilters(request);

            return paged ? ExecutePaged<GridModel>(request) : (Execute<ResponseModel<GridModel>>(request) ?? new ResponseModel<GridModel>());
        }

        private void ApplyCoverFilters(RestRequest request)
        {
            if (settings.CoverStyle != "any")
            {
                request.AddQueryParameter("styles", settings.CoverStyle);
            }
            if (settings.CoverDimension != "any")
            {
                request.AddQueryParameter("dimensions", settings.CoverDimension);
            }
            if (settings.CoverType != "any")
            {
                request.AddQueryParameter("types", settings.CoverType);
            }
            if (!string.IsNullOrEmpty(settings.CoverNsfw))
            {
                request.AddQueryParameter("nsfw", settings.CoverNsfw);
            }
            if (!string.IsNullOrEmpty(settings.CoverHumor))
            {
                request.AddQueryParameter("humor", settings.CoverHumor);
            }
            if (!string.IsNullOrEmpty(settings.CoverEpilepsy))
            {
                request.AddQueryParameter("epilepsy", settings.CoverEpilepsy);
            }
        }

        public ResponseModel<HeroModel> getSGDBGameHero(int gameId, bool paged = false)
        {
            // Note: Relative path without leading slash prevents stripping /api/v2/
            var request = new RestRequest("heroes/game/{id}", Method.GET);
            request.AddUrlSegment("id", gameId.ToString());
            ApplyHeroFilters(request);

            return paged ? ExecutePaged<HeroModel>(request) : (Execute<ResponseModel<HeroModel>>(request) ?? new ResponseModel<HeroModel>());
        }

        public ResponseModel<HeroModel> getSGDBGameHeroByAppId(string platform, string gameId, bool paged = false)
        {
            var request = new RestRequest("heroes/{platform}/{gameId}", Method.GET);
            request.AddUrlSegment("platform", platform);
            request.AddUrlSegment("gameId", gameId);
            ApplyHeroFilters(request);

            return paged ? ExecutePaged<HeroModel>(request) : (Execute<ResponseModel<HeroModel>>(request) ?? new ResponseModel<HeroModel>());
        }

        private void ApplyHeroFilters(RestRequest request)
        {
            if (settings.BackgroundStyle != "any")
            {
                request.AddQueryParameter("styles", settings.BackgroundStyle);
            }
            if (settings.BackgroundDimension != "any")
            {
                request.AddQueryParameter("dimensions", settings.BackgroundDimension);
            }
            if (settings.BackgroundType != "any")
            {
                request.AddQueryParameter("types", settings.BackgroundType);
            }
            if (!string.IsNullOrEmpty(settings.BackgroundNsfw))
            {
                request.AddQueryParameter("nsfw", settings.BackgroundNsfw);
            }
            if (!string.IsNullOrEmpty(settings.BackgroundHumor))
            {
                request.AddQueryParameter("humor", settings.BackgroundHumor);
            }
            if (!string.IsNullOrEmpty(settings.BackgroundEpilepsy))
            {
                request.AddQueryParameter("epilepsy", settings.BackgroundEpilepsy);
            }
        }

        public ResponseModel<MediaModel> getSGDBGameLogo(int gameId, bool paged = false)
        {
            var request = new RestRequest("logos/game/{gameId}", Method.GET);
            request.AddUrlSegment("gameId", gameId.ToString());
            ApplyIconOrLogoFilters(request, isLogo: true);

            return paged ? ExecutePaged<MediaModel>(request) : (Execute<ResponseModel<MediaModel>>(request) ?? new ResponseModel<MediaModel>());
        }

        public ResponseModel<MediaModel> getSGDBGameLogoByAppId(string platform, string gameId, bool paged = false)
        {
            var request = new RestRequest("logos/{platform}/{gameId}", Method.GET);
            request.AddUrlSegment("platform", platform);
            request.AddUrlSegment("gameId", gameId);
            ApplyIconOrLogoFilters(request, isLogo: true);

            return paged ? ExecutePaged<MediaModel>(request) : (Execute<ResponseModel<MediaModel>>(request) ?? new ResponseModel<MediaModel>());
        }

        public ResponseModel<MediaModel> getSGDBGameIcon(int gameId, bool paged = false)
        {
            var request = new RestRequest("icons/game/{gameId}", Method.GET);
            request.AddUrlSegment("gameId", gameId.ToString());
            ApplyIconOrLogoFilters(request, isLogo: false);

            return paged ? ExecutePaged<MediaModel>(request) : (Execute<ResponseModel<MediaModel>>(request) ?? new ResponseModel<MediaModel>());
        }

        public ResponseModel<MediaModel> getSGDBGameIconByAppId(string platform, string gameId, bool paged = false)
        {
            var request = new RestRequest("icons/{platform}/{gameId}", Method.GET);
            request.AddUrlSegment("platform", platform);
            request.AddUrlSegment("gameId", gameId);
            ApplyIconOrLogoFilters(request, isLogo: false);

            return paged ? ExecutePaged<MediaModel>(request) : (Execute<ResponseModel<MediaModel>>(request) ?? new ResponseModel<MediaModel>());
        }

        private void ApplyIconOrLogoFilters(RestRequest request, bool isLogo)
        {
            if (settings.IconStyle != "any")
            {
                // Icons API only supports 'official' and 'custom'; skip logo-only styles ('white', 'black')
                if (isLogo || (!string.Equals(settings.IconStyle, "white", StringComparison.OrdinalIgnoreCase) &&
                               !string.Equals(settings.IconStyle, "black", StringComparison.OrdinalIgnoreCase)))
                {
                    request.AddQueryParameter("styles", settings.IconStyle);
                }
            }
            if (settings.IconType != "any")
            {
                request.AddQueryParameter("types", settings.IconType);
            }
            if (!string.IsNullOrEmpty(settings.IconNsfw))
            {
                request.AddQueryParameter("nsfw", settings.IconNsfw);
            }
            if (!string.IsNullOrEmpty(settings.IconHumor))
            {
                request.AddQueryParameter("humor", settings.IconHumor);
            }
            if (!string.IsNullOrEmpty(settings.IconEpilepsy))
            {
                request.AddQueryParameter("epilepsy", settings.IconEpilepsy);
            }
        }

        public SearchModel getGameSGDBFuzzySearch(string gameTitle)
        {
            if (string.IsNullOrWhiteSpace(gameTitle))
            {
                return null;
            }

            var gameListResponse = getSGDBGames(gameTitle);
            if (gameListResponse?.success == true && gameListResponse.data?.Count > 0)
            {
                return gameListResponse.data[0];
            }

            return null;
        }

        public List<SearchModel> getGameListSGDB(string gameTitle)
        {
            if (string.IsNullOrWhiteSpace(gameTitle))
            {
                return new List<SearchModel>();
            }

            var gameListResponse = getSGDBGames(gameTitle);
            if (gameListResponse?.success == true && gameListResponse.data != null)
            {
                return gameListResponse.data;
            }

            return new List<SearchModel>();
        }

        public string getCoverImageUrl(SearchModel gameSearchItem, string platform, string gameId)
        {
            if (!string.IsNullOrEmpty(platform) && !string.IsNullOrEmpty(gameId))
            {
                var grid = getSGDBGameGridByAppId(platform, gameId);
                if (grid?.success == true && grid.data?.Count > 0)
                {
                    return grid.data[0].url;
                }
            }

            if (gameSearchItem != null)
            {
                var grid = getSGDBGameGridCover(gameSearchItem.id);
                if (grid?.success == true && grid.data?.Count > 0)
                {
                    return grid.data[0].url;
                }
            }

            return null;
        }

        public List<GridModel> getCoverImages(GenericItemOption searchSelection, string platform, string gameId)
        {
            if (!string.IsNullOrEmpty(platform) && !string.IsNullOrEmpty(gameId))
            {
                var grid = getSGDBGameGridByAppId(platform, gameId, paged: true);
                if (grid?.success == true && grid.data?.Count > 0)
                {
                    return grid.data;
                }
            }

            if (searchSelection != null && int.TryParse(searchSelection.Description, out int parsedId))
            {
                var grid = getSGDBGameGridCover(parsedId, paged: true);
                if (grid?.success == true && grid.data?.Count > 0)
                {
                    return grid.data;
                }
            }

            return null;
        }

        public string getHeroImageUrl(SearchModel gameSearchItem, string platform, string gameId)
        {
            if (!string.IsNullOrEmpty(platform) && !string.IsNullOrEmpty(gameId))
            {
                var hero = getSGDBGameHeroByAppId(platform, gameId);
                if (hero?.success == true && hero.data?.Count > 0)
                {
                    return hero.data[0].url;
                }
            }

            if (gameSearchItem != null)
            {
                var hero = getSGDBGameHero(gameSearchItem.id);
                if (hero?.success == true && hero.data?.Count > 0)
                {
                    return hero.data[0].url;
                }
            }

            return null;
        }

        public List<HeroModel> getHeroImages(GenericItemOption searchSelection, string platform, string gameId)
        {
            if (!string.IsNullOrEmpty(platform) && !string.IsNullOrEmpty(gameId))
            {
                var hero = getSGDBGameHeroByAppId(platform, gameId, paged: true);
                if (hero?.success == true && hero.data?.Count > 0)
                {
                    return hero.data;
                }
            }

            if (searchSelection != null && int.TryParse(searchSelection.Description, out int parsedId))
            {
                var hero = getSGDBGameHero(parsedId, paged: true);
                if (hero?.success == true && hero.data?.Count > 0)
                {
                    return hero.data;
                }
            }

            return null;
        }

        public string getLogoImageUrl(SearchModel gameSearchItem, string platform, string gameId)
        {
            if (!string.IsNullOrEmpty(platform) && !string.IsNullOrEmpty(gameId))
            {
                var logo = getSGDBGameLogoByAppId(platform, gameId);
                if (logo?.success == true && logo.data?.Count > 0)
                {
                    return logo.data[0].url;
                }
            }

            if (gameSearchItem != null)
            {
                var logo = getSGDBGameLogo(gameSearchItem.id);
                if (logo?.success == true && logo.data?.Count > 0)
                {
                    return logo.data[0].url;
                }
            }

            return null;
        }

        public List<MediaModel> getLogoImages(GenericItemOption searchSelection, string platform, string gameId)
        {
            if (!string.IsNullOrEmpty(platform) && !string.IsNullOrEmpty(gameId))
            {
                var logo = getSGDBGameLogoByAppId(platform, gameId, paged: true);
                if (logo?.success == true && logo.data?.Count > 0)
                {
                    return logo.data;
                }
            }

            if (searchSelection != null && int.TryParse(searchSelection.Description, out int parsedId))
            {
                var logo = getSGDBGameLogo(parsedId, paged: true);
                if (logo?.success == true && logo.data?.Count > 0)
                {
                    return logo.data;
                }
            }

            return null;
        }

        public string getIconImageUrl(SearchModel gameSearchItem, string platform, string gameId)
        {
            if (!string.IsNullOrEmpty(platform) && !string.IsNullOrEmpty(gameId))
            {
                var icon = getSGDBGameIconByAppId(platform, gameId);
                if (icon?.success == true && icon.data?.Count > 0)
                {
                    return icon.data[0].url;
                }
            }

            if (gameSearchItem != null)
            {
                var icon = getSGDBGameIcon(gameSearchItem.id);
                if (icon?.success == true && icon.data?.Count > 0)
                {
                    return icon.data[0].url;
                }
            }

            return null;
        }

        public List<MediaModel> getIconImages(GenericItemOption searchSelection, string platform, string gameId)
        {
            if (!string.IsNullOrEmpty(platform) && !string.IsNullOrEmpty(gameId))
            {
                var icon = getSGDBGameIconByAppId(platform, gameId, paged: true);
                if (icon?.success == true && icon.data?.Count > 0)
                {
                    return icon.data;
                }
            }

            if (searchSelection != null && int.TryParse(searchSelection.Description, out int parsedId))
            {
                var icon = getSGDBGameIcon(parsedId, paged: true);
                if (icon?.success == true && icon.data?.Count > 0)
                {
                    return icon.data;
                }
            }

            return null;
        }
    }
}
