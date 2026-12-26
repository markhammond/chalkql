package chalk.planner.rpc;

import chalk.planner.Coded;
import chalk.planner.ErrorCode;
import chalk.planner.UnsupportedFeatureException;
import chalk.planner.catalog.InvalidCatalogException;
import chalk.planner.rpc.v1.PlanError;
import chalk.planner.rpc.v1.Violation;
import io.grpc.Metadata;
import io.grpc.Status;
import io.grpc.StatusRuntimeException;
import java.util.UUID;
import org.apache.calcite.plan.RelOptPlanner;
import org.apache.calcite.runtime.CalciteContextException;
import org.apache.calcite.sql.parser.SqlParseException;
import org.apache.calcite.sql.parser.SqlParserPos;
import org.apache.calcite.tools.ValidationException;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

/**
 * Exception → gRPC status plus a {@link PlanError} in the {@code chalk-plan-error-bin} trailer
 * (docs/design/03-planner.md §7). The trailer rather than {@code google.rpc.Status} details, so
 * neither side needs the googleapis protos (D25).
 */
public final class PlanErrors {
  private static final Logger LOG = LoggerFactory.getLogger(PlanErrors.class);

  /** The trailer every failed Plan or RegisterCatalog call carries. */
  public static final Metadata.Key<byte[]> TRAILER =
      Metadata.Key.of("chalk-plan-error-bin", Metadata.BINARY_BYTE_MARSHALLER);

  /**
   * The most characters of a message an error carries (D337, F174). A client refuses response
   * headers past its limit and drops the whole connection with them, failing every call in flight
   * on it, so what is sent in a trailer is bounded here. No message a person reads is longer, and
   * Calcite's long ones repeat themselves — one argument type per argument, say.
   */
  public static final int MESSAGE_LIMIT = 4096;

  /**
   * The most bytes an error's trailer and status description may take on the wire: half the 1 MB
   * of response headers the client accepts. Once messages are bounded, only a refusal's table model
   * can reach it, and that is left out rather than sent.
   */
  public static final int TRAILER_BUDGET = 512 * 1024;

  private PlanErrors() {}

  /** Maps a planning failure to the status and trailer the client expects. */
  public static StatusRuntimeException toStatus(Throwable error) {
    if (error instanceof SqlParseException parse) {
      return build(
          Status.INVALID_ARGUMENT,
          PlanErrorKind.PARSE,
          ErrorCode.SQL_SYNTAX,
          message(parse),
          parse.getPos());
    }
    if (error instanceof ValidationException validation) {
      Throwable cause = validation.getCause() == null ? validation : validation.getCause();
      if (cause instanceof CalciteContextException context) {
        return validation(context);
      }
      return build(
          Status.INVALID_ARGUMENT,
          PlanErrorKind.VALIDATION,
          ErrorCode.SQL_VALIDATION,
          message(cause),
          null);
    }
    if (error instanceof CalciteContextException context) {
      return validation(context);
    }
    // Valid SQL the entitlements refuse (D143). PERMISSION_DENIED rather than INVALID_ARGUMENT: the
    // statement is well formed and the planner could express it perfectly well; it is declining to,
    // and a client that retries with different values will be declined again.
    if (error instanceof chalk.planner.entitlement.PolicyException policy) {
      return policy(policy);
    }
    // A statement naming one of the planner's own markers (D223). INVALID_REQUEST rather than PARSE:
    // the text parses perfectly well and the planner is declining to plan it, because the name would
    // shadow a rewrite rather than resolve to anything the host declared.
    if (error instanceof chalk.planner.ReservedNames.ReservedNameException reserved) {
      return build(
          Status.INVALID_ARGUMENT,
          PlanErrorKind.INVALID_REQUEST,
          ErrorCode.RESERVED_NAME,
          reserved.getMessage(),
          null);
    }
    // A parameter value hint this statement's parameters cannot be about (D284). Refused rather
    // than ignored, so a misspelt or mistyped hint cannot silently become "no hint" and leave the
    // caller wondering why the plan did not move. The message names the parameter and the two
    // types; it never carries the hint's value.
    if (error instanceof chalk.planner.plan.ParameterHintCheck.InvalidHintException hint) {
      return build(
          Status.INVALID_ARGUMENT,
          PlanErrorKind.INVALID_REQUEST,
          ErrorCode.PARAMETER_BINDING,
          hint.getMessage(),
          null);
    }
    // An extension this planner has no handler for, or one whose bytes are not what its type URL
    // names (step 26c, D212). Refused rather than ignored: a policy silently dropped is a policy not
    // enforced.
    if (error instanceof chalk.planner.ext.PlanExtensionRegistry.UnknownExtensionException unknown) {
      return build(
          Status.INVALID_ARGUMENT,
          PlanErrorKind.INVALID_REQUEST,
          ErrorCode.UNKNOWN_EXTENSION,
          unknown.getMessage(),
          null);
    }
    // A search this request's own options ended before there was a plan (D235). RESOURCE_EXHAUSTED
    // rather than UNIMPLEMENTED: the statement is fine, the rules are fine, and a caller that
    // retries with a larger budget gets a plan. The state travels in the trailer beside the message.
    if (error instanceof chalk.planner.plan.PlannerPipeline.PlanningAbortedException aborted) {
      return build(
          Status.RESOURCE_EXHAUSTED,
          PlanErrorKind.PLANNING_ABORTED,
          ErrorCode.PLANNING_ABORTED,
          aborted.getMessage(),
          0,
          0,
          0,
          0,
          PlannerServiceImpl.planningState(aborted.state(), 0L, 0L));
    }
    // A statement that is not totally ordered, under a request that required total ordering (D385).
    // FAILED_PRECONDITION: the statement is fine and the planner could plan it; the request's own
    // condition is what it does not meet, and the message names each clause that leaves it open.
    if (error instanceof chalk.planner.plan.TotalOrdering.NotTotallyOrderedException notTotallyOrdered) {
      return build(
          Status.FAILED_PRECONDITION,
          PlanErrorKind.TOTAL_ORDERING,
          ErrorCode.NOT_TOTALLY_ORDERED,
          notTotallyOrdered.getMessage(),
          null);
    }
    if (error instanceof UnsupportedFeatureException unsupported) {
      return build(
          Status.UNIMPLEMENTED,
          PlanErrorKind.UNSUPPORTED,
          unsupported.code(),
          unsupported.getMessage(),
          null);
    }
    if (error instanceof RelOptPlanner.CannotPlanException cannotPlan) {
      return build(
          Status.UNIMPLEMENTED,
          PlanErrorKind.UNSUPPORTED,
          ErrorCode.UNSUPPORTED_SQL,
          "This planner has no rule that plans this statement as written. "
              + cannotPlan.getMessage(),
          null);
    }
    // A shape version this planner does not hold (D271 (b), (e)). FAILED_PRECONDITION, like the two
    // it replaces, but what a client does with it is recover: register the version the message names
    // and retry once. Eviction and restart both arrive here, and neither is an error a host sees.
    if (error instanceof UnknownCatalogVersionException version) {
      return build(
          Status.FAILED_PRECONDITION,
          PlanErrorKind.UNKNOWN_CATALOG_VERSION,
          ErrorCode.STALE_PLAN,
          version.getMessage(),
          null);
    }
    if (error instanceof UnknownContextException unknown) {
      return build(
          Status.FAILED_PRECONDITION,
          PlanErrorKind.UNKNOWN_CONTEXT,
          ErrorCode.STALE_PLAN,
          unknown.getMessage(),
          null);
    }
    if (error instanceof EpochMismatchException mismatch) {
      return build(
          Status.FAILED_PRECONDITION,
          PlanErrorKind.EPOCH_MISMATCH,
          ErrorCode.STALE_PLAN,
          mismatch.getMessage(),
          null);
    }
    if (error instanceof IrVersionException version) {
      return build(
          Status.FAILED_PRECONDITION,
          PlanErrorKind.IR_VERSION,
          ErrorCode.IR_VERSION_MISMATCH,
          version.getMessage(),
          null);
    }
    if (error instanceof InvalidCatalogException invalid) {
      return build(
          Status.INVALID_ARGUMENT,
          PlanErrorKind.INVALID_CATALOG,
          invalid.code(),
          invalid.getMessage(),
          null);
    }
    // An argument the planner refuses: its own, naming the rule it meets, or one Calcite raised
    // over the statement's text.
    if (error instanceof IllegalArgumentException illegal) {
      return build(
          Status.INVALID_ARGUMENT,
          PlanErrorKind.VALIDATION,
          illegal instanceof Coded coded ? coded.code() : ErrorCode.SQL_VALIDATION,
          illegal.getMessage(),
          null);
    }

    // Anything else is ours to fix. The client gets a correlation id it can quote; the stack trace
    // stays in the log where it belongs.
    String correlationId = UUID.randomUUID().toString();
    LOG.error("Internal planner error [{}]", correlationId, error);
    return build(
        Status.INTERNAL,
        PlanErrorKind.INTERNAL,
        ErrorCode.INTERNAL,
        error.getClass().getName() + ": " + error.getMessage() + " [correlation id " + correlationId + "]",
        null);
  }

  /** A statement Calcite's validator refused, at the position it named. */
  /** Calcite's words for a parameter that nothing around it gives a type, as in {@code SELECT ?}. */
  static final String UNTYPED_PARAMETER = "Illegal use of dynamic parameter";

  /**
   * Whether Calcite refused a call for its operands' types, bytes where it wants text or beside text:
   * {@code Cannot apply '=' to arguments of type '<VARBINARY> = <VARCHAR>'. Supported form(s): …}.
   */
  private static boolean mixesBytesAndText(String message) {
    int from = message.indexOf("Cannot apply '");
    int forms = message.indexOf("Supported form(s)");
    if (from < 0 || forms < from) {
      return false;
    }
    String given = message.substring(from, forms);
    return given.contains("BINARY")
        && (given.contains("CHAR(") || given.contains("CHAR>") || message.substring(forms).contains("<CHARACTER>"));
  }

  private static StatusRuntimeException validation(CalciteContextException context) {
    String message = message(context);
    if (message.endsWith(UNTYPED_PARAMETER)) {
      // Nothing beside the parameter says what it is, as in `SELECT ? AS level`: say how to tell it.
      message +=
          ": nothing beside the parameter gives it a type. Write CAST(? AS DOUBLE), say, or declare its"
              + " type with the statement's parameter types.";
    } else if (mixesBytesAndText(message)) {
      message +=
          ". " + chalk.planner.plan.ChalkTypeCoercion.KEPT_APART + ".";
    }
    return build(
        Status.INVALID_ARGUMENT,
        PlanErrorKind.VALIDATION,
        ErrorCode.SQL_VALIDATION,
        message,
        context.getPosLine(),
        context.getPosColumn(),
        context.getEndPosLine(),
        context.getEndPosColumn(),
        null);
  }

  private static StatusRuntimeException build(
      Status status, PlanErrorKind kind, ErrorCode code, String message, SqlParserPos position) {
    if (position == null) {
      return build(status, kind, code, message, 0, 0, 0, 0, null);
    }
    return build(
        status,
        kind,
        code,
        message,
        position.getLineNum(),
        position.getColumnNum(),
        position.getEndLineNum(),
        position.getEndColumnNum(),
        null);
  }

  /**
   * A refusal, carrying what was refused and the result the statement would have had (D329), so a
   * host can answer in its own words and still return the table model. What was refused travels in
   * the violation, under the refusal's code; the result is the error's, whatever it refuses.
   */
  private static StatusRuntimeException policy(chalk.planner.entitlement.PolicyException policy) {
    String text = bounded(message(policy));
    PlanError.Builder error =
        PlanError.newBuilder()
            .setMessage(text)
            .addViolations(
                Violation.newBuilder()
                    .setCode(policy.code().wireName())
                    .setKind(PlanErrorKind.POLICY.wireName())
                    .setMessage(text)
                    .setTable(policy.table())
                    .setColumn(policy.column())
                    .setUse(policy.use())
                    .addAllPermitted(policy.permitted()))
            .addAllDisclosures(policy.disclosures().stream().map(PlanErrors::word).toList());
    chalk.ir.v1.RowType output = policy.output();
    if (output != null) {
      error.setOutput(output);
    }
    return send(Status.PERMISSION_DENIED, error.build());
  }

  /** An error that breaks one rule, which is every error the planner raises today. */
  private static StatusRuntimeException build(
      Status status,
      PlanErrorKind kind,
      ErrorCode code,
      String message,
      int line,
      int column,
      int endLine,
      int endColumn,
      chalk.planner.rpc.v1.@org.checkerframework.checker.nullness.qual.Nullable PlanningState state) {
    String text = message == null ? kind.wireName() : bounded(message);
    PlanError.Builder builder =
        PlanError.newBuilder()
            .setMessage(text)
            .setLine(line)
            .setColumn(column)
            .setEndLine(endLine)
            .setEndColumn(endColumn)
            .addViolations(
                Violation.newBuilder()
                    .setCode(code.wireName())
                    .setKind(kind.wireName())
                    .setMessage(text));
    if (state != null) {
      builder.setPlanningState(state);
    }
    return send(status, builder.build());
  }

  private static StatusRuntimeException send(Status status, PlanError error) {
    PlanError sent = withinBudget(error);
    Metadata trailers = new Metadata();
    trailers.put(TRAILER, sent.toByteArray());
    return status.withDescription(sent.getMessage()).asRuntimeException(trailers);
  }

  /**
   * {@code text}, cut to {@link #MESSAGE_LIMIT} characters and saying how much was left out. The
   * cut never splits a surrogate pair. The client still ends the message with its code.
   */
  public static String bounded(String text) {
    if (text.length() <= MESSAGE_LIMIT) {
      return text;
    }
    int end = MESSAGE_LIMIT;
    if (Character.isHighSurrogate(text.charAt(end - 1))) {
      end--;
    }
    return text.substring(0, end) + "… (" + (text.length() - end) + " more characters)";
  }

  /**
   * {@code error} as it may be sent: whole when it fits {@link #TRAILER_BUDGET}, and otherwise
   * without the refused statement's table model, its message saying so. Nothing else in an error
   * can grow past the budget once its messages are bounded.
   */
  static PlanError withinBudget(PlanError error) {
    if (wireSize(error) <= TRAILER_BUDGET
        || (!error.hasOutput() && error.getDisclosuresCount() == 0)) {
      return error;
    }
    return error.toBuilder()
        .clearOutput()
        .clearDisclosures()
        .setMessage(
            error.getMessage()
                + " The statement's table model is left out: it is too large to send with an"
                + " error.")
        .build();
  }

  /**
   * An error's size on the wire, at worst: the trailer is base64, and the status description is
   * percent-encoded UTF-8, up to nine bytes for one character.
   */
  public static long wireSize(PlanError error) {
    return 4L * ((error.getSerializedSize() + 2) / 3) + 9L * error.getMessage().length();
  }

  /**
   * A disclosure as the word a batch's {@code chalk.disclosure} metadata carries (D218 amended): the
   * wire enum's name with its prefix dropped, and FULL for none.
   */
  private static String word(chalk.planner.rpc.v1.ReportedDisclosure disclosure) {
    return switch (disclosure) {
      case REPORTED_DISCLOSURE_UNSPECIFIED, UNRECOGNIZED -> "FULL";
      default -> disclosure.name().substring("REPORTED_DISCLOSURE_".length());
    };
  }

  private static String message(Throwable error) {
    return error.getMessage() == null ? error.toString() : error.getMessage();
  }

  /**
   * The (instance_id, shape_version) a request names is not one this planner holds, or a delta's
   * base is not (D271 (b), design 44 §5). Memory policy and never correctness: the client registers
   * the version named here and retries once.
   */
  public static final class UnknownCatalogVersionException extends RuntimeException {
    private static final long serialVersionUID = 1L;

    private final String instanceId;
    private final String version;

    public UnknownCatalogVersionException(String instanceId, String version) {
      this(instanceId, version, "the shape a plan names. Register it and retry.");
    }

    public UnknownCatalogVersionException(String instanceId, String version, String what) {
      super(
          "This planner holds no catalog version '"
              + version
              + "' for engine instance '"
              + instanceId
              + "': "
              + what);
      this.instanceId = instanceId;
      this.version = version;
    }

    /** The engine instance the missing version belongs to. */
    public String instanceId() {
      return instanceId;
    }

    /** The version that is missing, which is what the client registers before retrying. */
    public String version() {
      return version;
    }
  }

  /** The (context_id) named by a request is not registered. Retired from the request path by D271. */
  public static final class UnknownContextException extends RuntimeException {
    private static final long serialVersionUID = 1L;

    public UnknownContextException(String contextId) {
      super(
          "No catalog is registered under context id '"
              + contextId
              + "'. Call RegisterCatalog before Plan.");
    }
  }

  /** The catalog is registered but at a different epoch than the request names. */
  public static final class EpochMismatchException extends RuntimeException {
    private static final long serialVersionUID = 1L;

    public EpochMismatchException(String contextId, long requested, long registered) {
      super(
          "Catalog '"
              + contextId
              + "' is registered at epoch "
              + registered
              + " but the request names epoch "
              + requested
              + ". Re-register the catalog, or re-read it and retry.");
    }
  }

  /** The client speaks an IR version this planner cannot serve. */
  public static final class IrVersionException extends RuntimeException {
    private static final long serialVersionUID = 1L;

    public IrVersionException(int clientVersion, int min, int max) {
      super(
          "This planner serves IR versions "
              + min
              + ".."
              + max
              + "; the client speaks version "
              + clientVersion
              + ".");
    }
  }
}
