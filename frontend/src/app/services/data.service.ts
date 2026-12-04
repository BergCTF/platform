import { Injectable } from "@angular/core";
import { HttpErrorResponse } from "@angular/common/http";
import { ApiService } from "./api.service";
import { webSocket, WebSocketSubject } from "rxjs/webSocket";
import {
  BehaviorSubject,
  Observable,
  ReplaySubject,
  combineLatest,
  distinctUntilChanged,
  filter,
  map,
  mergeMap,
  repeat,
  retry,
  share,
  shareReplay,
  Subscription,
  take,
  tap,
  timer,
} from "rxjs";
import {
  Challenge,
  CurrentPlayer,
  Instance,
  Metadata,
  Page,
  Player,
  Solve,
  Team,
  WebSocketMessage,
} from "../api-model";
import { LoginResponse, OidcSecurityService } from "angular-auth-oidc-client";
import {
  ChallengeDetail,
  ChallengeDetailCategory,
  PlayerDetail,
  ScoreboardChallengeByCategory as ScoreboardChallengesByCategory,
  ScoreboardChallengeEntry,
  ScoreboardRanking,
  SolveDetail,
  TeamDetail,
  TeamSolveDetail,
  ActivityEntry,
} from "../model";
import { HelperService } from "./helper.service";
import { Router } from "@angular/router";

@Injectable({
  providedIn: "root",
})
export class DataService {
  private _webSocket: WebSocketSubject<WebSocketMessage<any>> | null = null;
  private _webSocketSubscription: Subscription | null = null;
  private _lastResentWebSocketToken: string | null = null;
  private _currentPlayer = new BehaviorSubject<CurrentPlayer | null>(null);
  private _currentTeamJoinToken = new BehaviorSubject<string | null>(null);
  private _currentPlayerId = new BehaviorSubject<string | null>(null);
  private _players = new ReplaySubject<readonly Player[]>(1);
  private _challenges = new ReplaySubject<readonly Challenge[]>(1);
  private _teams = new ReplaySubject<readonly Team[]>(1);
  private _solves = new ReplaySubject<readonly Solve[]>(1);
  private _pages = new BehaviorSubject<readonly Page[]>([]);
  private _metadata = new ReplaySubject<Metadata>(1);
  private _instance = new BehaviorSubject<Instance>(new Instance());
  private _hasCTFStarted = new BehaviorSubject<boolean>(false);
  private _hasCTFEnded = new BehaviorSubject<boolean>(false);
  private _hasFreezeStarted = new BehaviorSubject<boolean>(false);
  private _hasFreezeEnded = new BehaviorSubject<boolean>(false);
  private _lastPlayers: readonly Player[] = [];
  private _lastChallenges: readonly Challenge[] = [];
  private _lastTeams: readonly Team[] = [];
  private _lastSolves: readonly Solve[] = [];
  private _pingSent = false;
  private _lastCounterSent = 0;
  private _lastCounterReceived = 0;
  private _secondTimer = timer(0, 1000).pipe(share());

  public readonly challenges: Observable<readonly Challenge[]> =
    this._challenges
      .asObservable()
      .pipe(tap((c) => (this._lastChallenges = c)));
  public readonly players: Observable<readonly Player[]> = this._players
    .asObservable()
    .pipe(tap((p) => (this._lastPlayers = p)));
  public readonly pages: Observable<readonly Page[]> =
    this._pages.asObservable();
  public readonly teams: Observable<readonly Team[]> = this._teams
    .asObservable()
    .pipe(tap((t) => (this._lastTeams = t)));
  public readonly solves: Observable<readonly Solve[]> = this._solves
    .asObservable()
    .pipe(tap((s) => (this._lastSolves = s)));
  public readonly currentPlayer: Observable<CurrentPlayer | null> =
    this._currentPlayer.asObservable();
  public readonly currentPlayerId: Observable<string | null> =
    this._currentPlayerId.asObservable();
  public readonly currentTeamJoinToken: Observable<string | null> =
    this._currentTeamJoinToken.asObservable().pipe(distinctUntilChanged());
  public readonly instance: Observable<Instance> =
    this._instance.asObservable();
  public readonly metadata: Observable<Metadata> =
    this._metadata.asObservable();
  public readonly hasCTFStarted: Observable<boolean> =
    this._hasCTFStarted.asObservable();
  public readonly hasCTFEnded: Observable<boolean> =
    this._hasCTFEnded.asObservable();
  public readonly hasFreezeStarted: Observable<boolean> =
    this._hasFreezeStarted.asObservable();
  public readonly hasFreezeEnded: Observable<boolean> =
    this._hasFreezeEnded.asObservable();
  public readonly loginEvents: Observable<LoginResponse>;
  public isDisconnected = false;
  public isAuthenticated = false;

  constructor(
    private apiService: ApiService,
    private helper: HelperService,
    private router: Router,
    private oidcSecurityService: OidcSecurityService,
  ) {
    this.loginEvents = this.oidcSecurityService.checkAuth().pipe(share());
    this.loginEvents.subscribe((loginResponse: LoginResponse) => {
      const { isAuthenticated, userData, accessToken, idToken, configId } =
        loginResponse;

      if (isAuthenticated) {
        this._currentPlayerId.next(userData["sub"]);
        this.refreshCurrentPlayer().subscribe({
          error: (err) => this.handleRejectedSession(err),
        });
      } else {
        this._currentPlayerId.next(null);
      }

      this.isAuthenticated = isAuthenticated;

      let redirectUrl = localStorage.getItem("urlBeforeAuthChange");
      localStorage.setItem("urlBeforeAuthChange", "");

      if (redirectUrl != null && redirectUrl != "") {
        this.router.navigateByUrl(redirectUrl, {
          onSameUrlNavigation: "reload",
          skipLocationChange: false,
        });
      }
    });

    timer(10, 5000).subscribe((counter) => {
      if (
        this._pingSent &&
        this._lastCounterSent != this._lastCounterReceived
      ) {
        this.isDisconnected = true;
      } else {
        this.isDisconnected = false;
      }
      this._lastCounterSent = counter;
      let message: WebSocketMessage<number> = {
        type: "ping",
        message: this._lastCounterSent,
      };
      this._pingSent = true;
      this._webSocket?.next(message);
    });

    this.getCurrentTeamDetail()
      .pipe(
        distinctUntilChanged((prev, curr) => {
          return curr?.name === prev?.name;
        }),
      )
      .subscribe((currentTeam) => {
        if (currentTeam) {
          this.refreshCurrentTeamJoinToken();
        } else {
          this._currentTeamJoinToken.next(null);
        }
      });

    combineLatest([this._secondTimer, this.metadata])
      .pipe(
        map((params) => {
          const [_, metadata] = params;
          let now = new Date();
          let start = new Date(metadata.start);
          return start <= now;
        }),
        distinctUntilChanged(),
      )
      .subscribe((started) => {
        this._hasCTFStarted.next(started);
        if (started) {
          // Poll challenges until they are available after ctf start.
          // This is needed since local (client) time might be slightly ahead of the remote server time.
          let challengePollTimerSubscription = timer(0, 1000)
            .pipe(take(60 * 3))
            .subscribe((_) => {
              this.apiService.getChallenges().subscribe((challenges) => {
                if (challenges.length != 0) {
                  // Stop polling as soon as we get a result that has challenge entries.
                  challengePollTimerSubscription.unsubscribe();
                  this._challenges.next(Object.freeze(challenges));
                }
              });
            });
        }
      });

    combineLatest([this._secondTimer, this.metadata])
      .pipe(
        map((params) => {
          const [_, metadata] = params;
          let now = new Date();
          let end = new Date(metadata.end);
          return end <= now;
        }),
        distinctUntilChanged(),
      )
      .subscribe((ended) => {
        this._hasCTFEnded.next(ended);
      });

    combineLatest([this._secondTimer, this.metadata])
      .pipe(
        map((params) => {
          const [_, metadata] = params;
          let now = new Date();
          if (metadata.freezeStart) {
            let freezeStart = new Date(metadata.freezeStart);
            return freezeStart <= now;
          }
          return false;
        }),
        distinctUntilChanged(),
      )
      .subscribe((freezeStarted) => {
        this._hasFreezeStarted.next(freezeStarted);
      });

    combineLatest([this._secondTimer, this.metadata])
      .pipe(
        map((params) => {
          const [_, metadata] = params;
          let now = new Date();
          if (metadata.freezeEnd) {
            let freezeEnd = new Date(metadata.freezeEnd);
            return freezeEnd <= now;
          }
          return false;
        }),
        distinctUntilChanged(),
      )
      .subscribe((freezeEnded) => {
        this._hasFreezeEnded.next(freezeEnded);
      });

    combineLatest([this.metadata, this.currentPlayer]).subscribe((params) => {
      const [metadata, currentPlayer] = params;

      if (!currentPlayer) return;

      let requiredAttributes = metadata.playerAttributes.filter(
        (a) => a.required,
      );
      let playerAttributes = new Set(Object.keys(currentPlayer.attributes));
      let missingAttributes = requiredAttributes.filter(
        (a) => !playerAttributes.has(a.name),
      );

      // Redirect to attribute page if the current player
      // does not have all required attributes set.
      if (missingAttributes.length != 0) {
        router.navigateByUrl("/player-attributes");
      }
    });
  }

  refreshAllData() {
    this.apiService.getMetadata().subscribe((metadata) => {
      this._metadata.next(Object.freeze(metadata));
    });
    this.apiService.getPages().subscribe((pages) => {
      this._pages.next(Object.freeze(pages.sort((a, b) => a.index - b.index)));
    });
    this.apiService.getPlayers().subscribe((players) => {
      this._players.next(Object.freeze(players));
    });
    this.apiService.getChallenges().subscribe((challenges) => {
      this._challenges.next(Object.freeze(challenges));
    });
    this.apiService.getTeams().subscribe((teams) => {
      this._teams.next(Object.freeze(teams));
    });
    this.apiService.getSolves().subscribe((solves) => {
      this._solves.next(Object.freeze(solves));
    });
    if (this.isAuthenticated) {
      this.apiService.getInstance().subscribe((instance) => {
        this._instance.next(Object.freeze(instance));
      });
    }
  }

  refreshWebSocket(accessToken: string | null) {
    this._webSocketSubscription?.unsubscribe();
    this._webSocket?.complete();
    let protocol = window.location.protocol == "https:" ? "wss" : "ws";
    this._webSocket = webSocket<WebSocketMessage<any>>({
      url: protocol + "://" + window.location.host + "/api/events",
      openObserver: {
        next: (_) => {
          // Use the current token on (re)connects, the initial one might have expired.
          this.oidcSecurityService.getAccessToken().subscribe((current) => {
            let message: WebSocketMessage<string | null> = {
              type: "auth",
              message: current || accessToken,
            };
            this._webSocket?.next(message);
          });
        },
      },
    });
    // Reconnect with exponential backoff, both after errors and after the
    // server closed the connection cleanly (which completes the observable
    // and would otherwise never trigger a retry).
    this._webSocketSubscription = this._webSocket
      .pipe(
        repeat({ delay: () => timer(1000) }),
        retry({
          delay: (error, count) => timer(1000 * Math.min(2 ** count, 32)),
          resetOnSuccess: true,
        }),
      )
      .subscribe((message) => {
        switch (message.type) {
          case "pong":
            {
              this._lastCounterReceived = message.message as number;
            }
            break;
          case "solve":
            {
              let solve = message.message as Solve;
              let modifiedSolves = this._lastSolves.filter((_) => true);
              modifiedSolves.push(solve);
              this._solves.next(Object.freeze(modifiedSolves));
            }
            break;
          case "team":
            {
              let team = message.message as Team;
              let modifiedTeams = this._lastTeams.filter((t) => t.id != team.id);
              modifiedTeams.push(team);
              this._teams.next(Object.freeze(modifiedTeams));
            }
            break;
          case "team-delete":
            {
              let teamId = message.message as string;
              let modifiedTeams = this._lastTeams.filter((t) => t.id != teamId);
              this._teams.next(Object.freeze(modifiedTeams));
            }
            break;
          case "player":
            {
              let player = message.message as Player;
              let modifiedPlayers = this._lastPlayers.filter(
                (t) => t.id != player.id,
              );
              modifiedPlayers.push(player);
              this._players.next(Object.freeze(modifiedPlayers));
            }
            break;
          case "player-delete":
            {
              let playerId = message.message as string;
              let modifiedPlayers = this._lastPlayers.filter(
                (t) => t.id != playerId,
              );
              this._players.next(Object.freeze(modifiedPlayers));
            }
            break;
          case "challenge":
            {
              let challenge = message.message as Challenge;
              let modifiedChallenges = this._lastChallenges.filter(
                (t) => t.name != challenge.name,
              );
              modifiedChallenges.push(challenge);
              this._challenges.next(Object.freeze(modifiedChallenges));
            }
            break;
          case "page":
            {
              let page = message.message as Page;
              let modifiedPages = structuredClone(this._pages.getValue()).filter(
                (p) => p.path != page.path,
              );
              modifiedPages.push(page);
              modifiedPages.sort((a, b) => a.index - b.index);
              this._pages.next(Object.freeze(modifiedPages));
            }
            break;
          case "instance":
            {
              // The message can be null (e.g. when an instance was deleted)
              let instance = message.message as Instance | null;
              if (
                instance != null &&
                instance.playerId == this._currentPlayerId.getValue()
              ) {
                this._instance.next(Object.freeze(instance));
              }
            }
            break;
          case "metadata":
            {
              let metadata = message.message as Metadata;
              this._metadata.next(Object.freeze(metadata));
            }
            break;
          case "current-player":
            {
              let playerId = message.message as string | null;
              var currentPlayerId: string | null =
                this._currentPlayerId.getValue();
              if (playerId != currentPlayerId) {
                this.oidcSecurityService
                  .getAccessToken()
                  .subscribe((accessToken) => {
                    if (accessToken && accessToken === this._lastResentWebSocketToken) {
                      // The server already refused this token.
                      this.verifySession();
                      return;
                    }
                    this._lastResentWebSocketToken = accessToken;
                    let message: WebSocketMessage<string | null> = {
                      type: "auth",
                      message: accessToken,
                    };
                    this._webSocket?.next(message);
                  });
              }
            }
            break;
          default:
            console.warn("Unknown websocket message type: " + message.type);
            break;
        }
      });
  }

  refreshMetadata(): Observable<Metadata> {
    return this.apiService.getMetadata().pipe(
      tap((metadata) => {
        this._metadata.next(Object.freeze(metadata));
      }),
    );
  }

  refreshChallenges(): Observable<Challenge[]> {
    return this.apiService.getChallenges().pipe(
      tap((challenges) => {
        this._challenges.next(Object.freeze(challenges));
      }),
    );
  }

  refreshPages(): Observable<Page[]> {
    return this.apiService.getPages().pipe(
      tap((pages) => {
        this._pages.next(
          Object.freeze(pages.sort((a, b) => a.index - b.index)),
        );
      }),
    );
  }

  /**
   * Checks if the current session is still accepted by the backend and drops it locally if not,
   * e.g. because the player got banned and their tokens were revoked.
   */
  private verifySession() {
    this.apiService.getCurrentPlayer().subscribe({
      next: (player) => this._currentPlayer.next(Object.freeze(player)),
      error: (err) => this.handleRejectedSession(err),
    });
  }

  private handleRejectedSession(err: unknown) {
    if (err instanceof HttpErrorResponse && (err.status === 401 || err.status === 403)) {
      console.warn("The session was rejected by the server, logging out locally.");
      this.logout(true);
    }
  }

  refreshCurrentPlayer(): Observable<CurrentPlayer | null> {
    return this.apiService.getCurrentPlayer().pipe(
      tap((player) => {
        this._currentPlayer.next(Object.freeze(player));
      }),
    );
  }

  refreshCurrentTeamJoinToken() {
    this.apiService.getCurrentTeam().subscribe((currentTeam) => {
      this._currentTeamJoinToken.next(currentTeam.joinToken);
    });
  }

  login() {
    localStorage.setItem("urlBeforeAuthChange", this.router.url);
    this.oidcSecurityService.authorize();
  }

  logout(local = false) {
    if (local) {
      this.oidcSecurityService.logoffLocal();
    } else {
      localStorage.setItem("urlBeforeAuthChange", this.router.url);
      this.oidcSecurityService.logoff().subscribe((_) => { });
    }
    this._currentPlayer.next(null);
    this._currentPlayerId.next(null);
    this.isAuthenticated = false;
  }

  addSolve(challengeName: string, flag: string) {
    return this.apiService.addSolve(challengeName, flag);
  }

  startInstance(challengeName: string) {
    this.apiService.startInstance(challengeName).subscribe((instance) => {
      this._instance.next(instance);
    });
  }

  stopInstance() {
    this.apiService.stopInstance().subscribe((instance) => {
      this._instance.next(instance);
    });
  }

  joinTeam(joinToken: string) {
    return this.apiService.joinTeam(joinToken).pipe(
      tap((currentTeam) => {
        this._currentTeamJoinToken.next(currentTeam.joinToken);
      }),
    );
  }

  createTeam(name: string) {
    return this.apiService.createTeam(name);
  }

  leaveTeam() {
    return this.apiService.leaveCurrentTeam();
  }

  setPlayerAttributes(attrs: Record<string, string>) {
    return this.apiService.setCurrentPlayerAttributes(attrs);
  }

  downloadFile(relativeUrl: string, filename: string) {
    if (this.isAuthenticated) {
      this.oidcSecurityService.getAccessToken().subscribe(token => {
        const a = document.createElement("a");
        a.href = relativeUrl + "?access_token=" + token;
        a.download = filename;
        a.click();
      });
    } else {
      const a = document.createElement("a");
      a.href = relativeUrl;
      a.download = filename;
      a.click();
    }
  }

  getCTFStart(): Observable<Date> {
    return this.metadata.pipe(
      map((m) => new Date(m.start)),
      distinctUntilChanged(),
    );
  }

  getCTFEnd(): Observable<Date> {
    return this.metadata.pipe(
      map((m) => new Date(m.end)),
      distinctUntilChanged(),
    );
  }

  areTeamsEnabled(): Observable<boolean> {
    return this.metadata.pipe(
      map((m) => m.teams),
      distinctUntilChanged(),
    );
  }

  getPlayerName(id: string): Observable<string> {
    return this.players.pipe(
      mergeMap((p) => p),
      filter((p) => p.id == id),
      map((p) => p.name),
      distinctUntilChanged(),
    );
  }

  getLoggedInPlayer(): Observable<Player | null> {
    return combineLatest([this.currentPlayerId, this.players]).pipe(
      map((params) => {
        const [currentPlayerId, players] = params;
        if (currentPlayerId) {
          return players.find((p) => p.id == currentPlayerId) || null;
        }
        return null;
      }),
    );
  }

  getSolveDetails(): Observable<readonly SolveDetail[]> {
    return combineLatest([
      this.solves,
      this.challenges,
      this.players,
      this.teams,
    ]).pipe(
      map((params) => {
        const [solves, challenges, players, teams] = params;
        return solves.map((s) =>
          this.toSolveDetail(
            s,
            challenges.find((c) => c.name == s.challengeName) || null,
            players,
            teams,
          ),
        );
      }),
    );
  }

  getActivityEntries(): Observable<readonly ActivityEntry[]> {
    return combineLatest([
      this.getSolveDetails(),
      this.getChallengeDetails(),
    ]).pipe(
      map((params) => {
        const [solveDetails, challengeDetails] = params;
        var entries = solveDetails.map((solveDetail) => {
          var entry = new ActivityEntry();
          entry.solve = solveDetail;
          entry.challenge =
            challengeDetails.find(
              (c) => c.challenge.name == solveDetail.challengeName,
            ) || null;
          return entry;
        });
        entries.sort(
          (a, b) => b.solve.solvedAt.getTime() - a.solve.solvedAt.getTime(),
        );
        return entries;
      }),
    );
  }

  getPrimaryChallengeCategories(): Observable<readonly string[]> {
    return this.challenges.pipe(
      map((c) => Object.freeze(this.getPrimaryCategories(c))),
    );
  }

  getChallengeDifficulties(): Observable<readonly string[]> {
    return this.challenges.pipe(
      map((challenges) => {
        return Object.freeze(
          [...new Set(challenges.flatMap((c) => c.difficulty))].sort(),
        );
      }),
    );
  }

  getChallengeDetailsByCategory(): Observable<
    readonly ChallengeDetailCategory[]
  > {
    return combineLatest([this.metadata, this.getChallengeDetails()]).pipe(
      map((params) => {
        const [metadata, challengeDetails] = params;
        let challenges = challengeDetails.map((c) => c.challenge);
        let categories = this.getPrimaryCategories(challenges);
        let result: ChallengeDetailCategory[] = [];
        for (let category of categories) {
          let challs = challengeDetails.filter(
            (c) => this.getPrimaryCategory(c.challenge) == category,
          );
          challs.sort((a, b) => this.compareChallengeDetails(a, b));
          let challengeDetailCategory = new ChallengeDetailCategory();
          challengeDetailCategory.category = category;
          challengeDetailCategory.challenges = challs;
          challengeDetailCategory.numTotal = challs.length;
          challengeDetailCategory.numSolved = challs.filter(
            (c) => c.solvedByPlayer || (metadata.teams && c.solvedByTeam),
          ).length;
          result.push(challengeDetailCategory);
        }
        return Object.freeze(result);
      }),
    );
  }

  private _getChallengeDetails = combineLatest([
    this.currentPlayerId,
    this.metadata,
    this.solves,
    this.players,
    this.teams,
    this.challenges,
  ]).pipe(
    map((params) => {
      const [currentPlayerId, metadata, solves, players, teams, challenges] =
        params;
      return Object.freeze(
        challenges.map((c) =>
          this.toChallengeDetail(
            metadata,
            c,
            currentPlayerId,
            solves,
            players,
            teams,
          ),
        ),
      );
    }),
    shareReplay(1),
  );
  getChallengeDetails(): Observable<readonly ChallengeDetail[]> {
    return this._getChallengeDetails;
  }

  getChallengeDetail(
    name: Observable<string | null>,
  ): Observable<ChallengeDetail | null> {
    return combineLatest([name, this.getChallengeDetails()]).pipe(
      map((params) => {
        const [name, challenges] = params;
        if (name == null) return null;
        var challenge =
          challenges.find((c) => c.challenge.name == name) || null;
        if (challenge == null) return null;
        return challenge;
      }),
    );
  }

  getCurrentTeamDetail(): Observable<TeamDetail | null> {
    let currentTeamId = combineLatest([this.currentPlayerId, this.teams]).pipe(
      map((params) => {
        const [currentPlayerId, teams] = params;
        if (currentPlayerId == null) return null;
        var team =
          teams.find((t) => t.players.includes(currentPlayerId)) || null;
        if (team == null) return null;
        return team.id;
      }),
    );
    return this.getTeamDetail(currentTeamId);
  }

  private _getTeamDetails = combineLatest([
    this.teams,
    this.players,
    this.solves,
    this.getChallengeDetails(),
  ]).pipe(
    map((params) => {
      const [teams, players, solves, challenges] = params;
      return Object.freeze(
        teams.map((t) => this.toTeamDetail(t, players, solves, challenges)),
      );
    }),
    shareReplay(1),
  );
  getTeamDetails(): Observable<readonly TeamDetail[]> {
    return this._getTeamDetails;
  }

  getTeamDetail(
    teamId: Observable<string | null>,
  ): Observable<TeamDetail | null> {
    return combineLatest([teamId, this.getTeamDetails()]).pipe(
      map((params) => {
        const [teamId, teams] = params;
        if (teamId == null) return null;
        var team = teams.find((t) => t.id == teamId) || null;
        if (team == null) return null;
        return team;
      }),
    );
  }

  private _getPlayerDetails = combineLatest([
    this.teams,
    this.players,
    this.solves,
    this.getChallengeDetails(),
  ]).pipe(
    map((params) => {
      const [teams, players, solves, challenges] = params;
      return players.map((p) =>
        this.toPlayerDetail(p, players, teams, solves, challenges),
      );
    }),
    shareReplay(1),
  );
  getPlayerDetails(): Observable<readonly PlayerDetail[]> {
    return this._getPlayerDetails;
  }

  getPlayerDetail(
    playerId: Observable<string | null>,
  ): Observable<PlayerDetail | null> {
    return combineLatest([playerId, this.getPlayerDetails()]).pipe(
      map((params) => {
        const [playerId, players] = params;
        if (playerId == null) return null;
        var player = players.find((t) => t.id == playerId) || null;
        if (player == null) return null;
        return player;
      }),
    );
  }

  private _getScoreboard = combineLatest([
    this.metadata,
    this.getPlayerDetails(),
    this.getTeamDetails(),
    this.getChallengeDetails(),
  ]).pipe(
    map((params) => {
      const [metadata, players, teams, challengesDetails] = params;
      var scoreboard: ScoreboardRanking[] = [];
      var challenges = challengesDetails.map((c) => c.challenge);
      var primaryCategories = this.getPrimaryCategories(challenges);
      if (metadata.teams) {
        for (let team of teams) {
          var ranking = new ScoreboardRanking();
          ranking.id = team.id;
          ranking.name = team.name;
          ranking.score = team.score;
          for (let category of primaryCategories) {
            let challs = challengesDetails.filter(
              (c) => this.getPrimaryCategory(c.challenge) == category,
            );
            challs.sort((a, b) => this.compareChallengeDetails(a, b));
            var challengesByCategory = new ScoreboardChallengesByCategory();
            challengesByCategory.category = category;
            challengesByCategory.scoreboardChallengeEntries = challs.map(
              (c) => {
                var entry = new ScoreboardChallengeEntry();
                entry.challenge = c.challenge;
                entry.solvedAt =
                  team.solves.find(
                    (s) => s.challengeName == entry.challenge.name,
                  )?.solvedAt || null;
                entry.solved = entry.solvedAt != null;
                return entry;
              },
            );
            challengesByCategory.numSolved =
              challengesByCategory.scoreboardChallengeEntries.filter(
                (c) => c.solved,
              ).length;
            challengesByCategory.numTotal =
              challengesByCategory.scoreboardChallengeEntries.length;
            ranking.challengesByCategory.push(challengesByCategory);
          }
          if (team.solves.length > 0) {
            ranking.lastSolveAt = team.solves
              .map((s) => s.solvedAt)
              .reduce((a, b) => (a > b ? a : b));
          }
          scoreboard.push(ranking);
        }
      } else {
        for (let player of players) {
          var ranking = new ScoreboardRanking();
          ranking.id = player.id;
          ranking.name = player.name;
          ranking.score = player.score;
          for (let category of primaryCategories) {
            let challs = challengesDetails.filter(
              (c) => this.getPrimaryCategory(c.challenge) == category,
            );
            challs.sort((a, b) => this.compareChallengeDetails(a, b));
            var challengesByCategory = new ScoreboardChallengesByCategory();
            challengesByCategory.category = category;
            challengesByCategory.scoreboardChallengeEntries = challs.map(
              (c) => {
                var entry = new ScoreboardChallengeEntry();
                entry.challenge = c.challenge;
                entry.solvedAt =
                  player.solves.find(
                    (s) => s.challengeName == entry.challenge.name,
                  )?.solvedAt || null;
                entry.solved = entry.solvedAt != null;
                return entry;
              },
            );
            challengesByCategory.numSolved =
              challengesByCategory.scoreboardChallengeEntries.filter(
                (c) => c.solved,
              ).length;
            challengesByCategory.numTotal =
              challengesByCategory.scoreboardChallengeEntries.length;
            ranking.challengesByCategory.push(challengesByCategory);
          }
          if (player.solves.length > 0) {
            ranking.lastSolveAt = player.solves
              .map((c) => c.solvedAt)
              .reduce((a, b) => (a > b ? a : b));
          }
          scoreboard.push(ranking);
        }
      }
      scoreboard.sort((a, b) => this.compareScoreboardRanking(a, b));
      var i = 1;
      for (let ranking of scoreboard) {
        ranking.rank = i;
        i += 1;
      }
      return Object.freeze(scoreboard);
    }),
    shareReplay(1),
  );
  getScoreboard(): Observable<readonly ScoreboardRanking[]> {
    return this._getScoreboard;
  }

  private toPlayerDetail(
    player: Player,
    players: readonly Player[],
    teams: readonly Team[],
    solves: readonly Solve[],
    challenges: readonly ChallengeDetail[],
  ): PlayerDetail {
    var playerDetail = new PlayerDetail();
    playerDetail.id = player.id;
    playerDetail.name = player.name;
    playerDetail.attributes = player.attributes;
    playerDetail.team =
      teams.find((t) => t.players.includes(player.id)) || null;
    playerDetail.solves = solves
      .filter((s) => s.playerId == player.id)
      .map((s) =>
        this.toSolveDetail(
          s,
          challenges.find((c) => c.challenge.name == s.challengeName)
            ?.challenge || null,
          players,
          teams,
        ),
      );
    playerDetail.solves.sort(
      (a, b) => b.solvedAt.getTime() - a.solvedAt.getTime(),
    );
    let solvedChallengeNames = playerDetail.solves.map((s) => s.challengeName);
    playerDetail.score = challenges
      .filter((c) => solvedChallengeNames.includes(c.challenge.name))
      .map((c) => c.value)
      .reduce((a, b) => a + b, 0);
    let plainChallenges = challenges.map((c) => c.challenge);
    let categories = this.getPrimaryCategories(plainChallenges);
    for (let category of categories) {
      playerDetail.categoryProgress.set(
        category,
        this.getCategoryProgress(
          category,
          plainChallenges,
          playerDetail.solves.map((s) => s.challengeName),
        ),
      );
    }
    return Object.freeze(playerDetail);
  }

  private toTeamDetail(
    team: Team,
    players: readonly Player[],
    solves: readonly Solve[],
    challenges: readonly ChallengeDetail[],
  ): TeamDetail {
    var teamDetail = new TeamDetail();
    teamDetail.id = team.id;
    teamDetail.name = team.name;
    teamDetail.players = players.filter((p) => team!.players.includes(p.id));
    let solvedChallengeNames = solves
      .filter((s) => team!.players.includes(s.playerId))
      .map((s) => s.challengeName);
    let solvedChallengeDetails = challenges.filter((c) =>
      solvedChallengeNames.includes(c.challenge.name),
    );
    teamDetail.solves = solvedChallengeDetails
      .flatMap((c) => c.teamSolves)
      .filter((s) => s.teamId == team.id);
    teamDetail.solves.sort(
      (a, b) => b.solvedAt.getTime() - a.solvedAt.getTime(),
    );
    teamDetail.score = solvedChallengeDetails
      .map((c) => c.value)
      .reduce((a, b) => a + b, 0);
    let plainChallenges = challenges.map((c) => c.challenge);
    let categories = this.getPrimaryCategories(plainChallenges);
    for (let category of categories) {
      teamDetail.categoryProgress.set(
        category,
        this.getCategoryProgress(
          category,
          plainChallenges,
          teamDetail.solves.map((s) => s.challengeName),
        ),
      );
    }
    return Object.freeze(teamDetail);
  }

  private toChallengeDetail(
    metadata: Metadata,
    challenge: Challenge,
    currentPlayerId: string | null,
    solves: readonly Solve[],
    players: readonly Player[],
    teams: readonly Team[],
  ) {
    var challDetail = new ChallengeDetail();
    challDetail.challenge = challenge;
    challDetail.playerSolves = solves
      .filter((s) => s.challengeName == challenge.name)
      .map((s) => this.toSolveDetail(s, challenge, players, teams));
    challDetail.playerSolves.sort(
      (a, b) => b.solvedAt.getTime() - a.solvedAt.getTime(),
    );
    var solvedPlayerIds = challDetail.playerSolves.map((s) => s.playerId);
    var teamsWithSolves = teams.filter((t) =>
      t.players.some((p) => solvedPlayerIds.includes(p)),
    );
    challDetail.teamSolves = teamsWithSolves.map((t) =>
      this.toTeamSolveDetail(t, challenge, solves, players),
    );
    challDetail.teamSolves.sort(
      (a, b) => b.solvedAt.getTime() - a.solvedAt.getTime(),
    );

    let max = metadata.challengeMaximumValue;
    let min = metadata.challengeMinimumValue;
    let decay = metadata.challengeSolvesBeforeMinimum;
    let numSolves = metadata.teams
      ? challDetail.teamSolves.length
      : challDetail.playerSolves.length;
    challDetail.value = Math.max(
      min,
      Math.ceil(
        ((min - max) / (decay * decay)) * (numSolves * numSolves) + max,
      ),
    );

    if (currentPlayerId) {
      challDetail.solvedByPlayer =
        solves.find(
          (s) =>
            s.challengeName == challenge.name && s.playerId == currentPlayerId,
        ) != undefined;
      var team = teams.find((t) => t.players.includes(currentPlayerId)) || null;
      if (team == null) {
        challDetail.solvedByTeam = false;
      } else {
        challDetail.solvedByTeam =
          challDetail.teamSolves.find((t) => t.teamId == team!.id) != undefined;
      }
    }
    return Object.freeze(challDetail);
  }

  private toTeamSolveDetail(
    team: Team,
    challenge: Challenge,
    solves: readonly Solve[],
    players: readonly Player[],
  ): TeamSolveDetail {
    var teamSolveDetail = new TeamSolveDetail();
    teamSolveDetail.challengeName = challenge.name;
    teamSolveDetail.challengeDisplayName = challenge.displayName;
    teamSolveDetail.teamId = team.id;
    teamSolveDetail.teamName = team.name;
    let teamChallengeSolves = solves.filter(
      (s) =>
        s.challengeName == challenge.name && team.players.includes(s.playerId),
    );
    teamChallengeSolves.sort(
      (a, b) => new Date(a.solvedAt).getTime() - new Date(b.solvedAt).getTime(),
    );
    teamSolveDetail.solvedAt = new Date(teamChallengeSolves[0].solvedAt);
    let playerIds = teamChallengeSolves.map((s) => s.playerId);
    teamSolveDetail.players = players.filter((p) => playerIds.includes(p.id));
    return Object.freeze(teamSolveDetail);
  }

  private toSolveDetail(
    solve: Solve,
    challenge: Challenge | null,
    players: readonly Player[],
    teams: readonly Team[],
  ): SolveDetail {
    var solveDetail = new SolveDetail();
    solveDetail.challengeName = solve.challengeName;
    solveDetail.challengeDisplayName =
      challenge?.displayName ?? solve.challengeName;
    solveDetail.playerId = solve.playerId;
    solveDetail.solvedAt = new Date(solve.solvedAt);
    solveDetail.playerName =
      players.find((p) => p.id == solve.playerId)?.name ?? "";
    var team = teams.find((t) => t.players.includes(solve.playerId)) || null;
    solveDetail.teamId = team?.id || null;
    solveDetail.teamName = team?.name || null;
    return Object.freeze(solveDetail);
  }

  private compareChallengeDetails(
    a: ChallengeDetail,
    b: ChallengeDetail,
  ): number {
    // Sort by value
    let valueDifference = a.value - b.value;
    if (valueDifference == 0) {
      // If value is equal, sort by author rated difficulty
      let difficultyDifference =
        this.helper.difficultyToNumber(a.challenge.difficulty) -
        this.helper.difficultyToNumber(b.challenge.difficulty);
      if (difficultyDifference == 0) {
        // Fallback to sort alphabetically
        return a.challenge.name.localeCompare(b.challenge.name);
      }
      return difficultyDifference;
    }
    return valueDifference;
  }

  private compareScoreboardRanking(
    a: ScoreboardRanking,
    b: ScoreboardRanking,
  ): number {
    // Sort by score (higher is better)
    let scoreDifference = b.score - a.score;
    if (scoreDifference == 0) {
      // If score is equal, solve by last solve (lower is better)
      let now = new Date().getTime();
      let lastSolveDifference =
        (a.lastSolveAt?.getTime() ?? now) - (b.lastSolveAt?.getTime() ?? now);
      if (lastSolveDifference == 0) {
        // If all else fails, sort alphabetically by team name (lower is better)
        return a.name.localeCompare(b.name);
      }
      return lastSolveDifference;
    }
    return scoreDifference;
  }

  private getCategoryProgress(
    category: string,
    challenges: readonly Challenge[],
    solvedChallengeNames: string[],
  ): number {
    let categoryChallenges = challenges.filter(
      (c) => this.getPrimaryCategory(c) == category,
    );
    let solvedChallenges = categoryChallenges.filter((challenge) =>
      solvedChallengeNames.some((solve) => solve === challenge.name),
    );
    return Math.floor(
      (solvedChallenges.length / categoryChallenges.length) * 100,
    );
  }

  private getPrimaryCategories(challenges: readonly Challenge[]) {
    return [
      ...new Set(challenges.map((c) => this.getPrimaryCategory(c))),
    ].sort();
  }

  private getPrimaryCategory(challenge: Challenge) {
    return this.helper.getPrimaryCategory(challenge.categories);
  }
}
