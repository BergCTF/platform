import { ChangeDetectionStrategy, Component, OnDestroy, OnInit } from "@angular/core";
import { DatePipe, Location } from "@angular/common";
import { ActivatedRoute, RouterLink } from "@angular/router";
import { map, Subscription } from "rxjs";
import { Instance, ProblemDetails } from "src/app/api-model";
import { DataService } from "src/app/services/data.service";
import { ChallengeStatusComponent } from "src/app/widgets/challenge-status/challenge-status.component";
import { HttpErrorResponse } from "@angular/common/http";
import { ChallengeDetail } from "src/app/model";
import { NgbNavModule } from "@ng-bootstrap/ng-bootstrap";
import { HelperService } from "src/app/services/helper.service";
import { SanitizeHtmlPipe } from "src/app/pipes/sanitize-html.pipe";

@Component({
  changeDetection: ChangeDetectionStrategy.Eager,
  selector: "app-challenge-detail",
  templateUrl: "./challenge-detail.component.html",
  styleUrl: "./challenge-detail.component.less",
  imports: [ChallengeStatusComponent, DatePipe, RouterLink, NgbNavModule, SanitizeHtmlPipe],
})
export class ChallengeDetailComponent implements OnInit, OnDestroy {
  challengeDetail: ChallengeDetail | null = null;
  instance: Instance | null = null;
  isFlagSubmitting = false;
  hasCTFEnded = false;
  areTeamsEnabled = false;
  flagErrorText: string | null = null;

  private challengeDetailSubscription: Subscription | null = null;
  private instanceSubscription: Subscription | null = null;
  private hasCTFEndedSubscription: Subscription | null = null;
  private areTeamsEnabledSubscription: Subscription | null = null;

  constructor(
    public dataService: DataService,
    public location: Location,
    public helper: HelperService,
    private route: ActivatedRoute,
  ) {}

  ngOnInit(): void {
    let name = this.route.params.pipe(map((params) => params["name"]));
    this.challengeDetailSubscription = this.dataService
      .getChallengeDetail(name)
      .subscribe((challengeDetail) => {
        this.challengeDetail = challengeDetail;
      });
    this.instanceSubscription = this.dataService.instance.subscribe(
      (instance) => {
        this.instance = instance;
      },
    );
    this.hasCTFEndedSubscription = this.dataService.hasCTFEnded.subscribe(
      (hasCTFEnded) => {
        this.hasCTFEnded = hasCTFEnded;
      },
    );
    this.areTeamsEnabledSubscription = this.dataService
      .areTeamsEnabled()
      .subscribe((areTeamsEnabled) => {
        this.areTeamsEnabled = areTeamsEnabled;
      });
  }

  ngOnDestroy(): void {
    this.challengeDetailSubscription?.unsubscribe();
    this.instanceSubscription?.unsubscribe();
    this.hasCTFEndedSubscription?.unsubscribe();
    this.areTeamsEnabledSubscription?.unsubscribe();
  }

  submitFlag(challenge: string, flag: string) {
    this.isFlagSubmitting = true;
    this.dataService
      .addSolve(challenge, flag)
      .subscribe({
        next: (_) => {
          this.flagErrorText = null;
        },
        error: (err) => {
          let httpError = err as HttpErrorResponse;
          let problemDetails = httpError.error as ProblemDetails;
          this.flagErrorText = problemDetails.detail;
        },
      })
      .add(() => {
        this.isFlagSubmitting = false;
      });
  }
}
